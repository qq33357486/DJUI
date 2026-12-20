// 发布核心：网页和 Node CLI 都只调用这里，避免两套发布规则漂移。
import {
  type DjuiSoundConfig,
  type PatchRunResult,
  createRuntimePageSnapshot,
  getDefaultSoundConfig,
  patchPageNodeTree,
  sanitizeSoundConfig,
} from './patches'
import { DJUI_PROTOCOL_VERSION } from '../types/protocolV6'
import { inspectPageV6, inspectProjectV6 } from './schemaV6'
import { findStaticActionIssues, formatStaticActionWarning, type StaticActionIssue } from './clickGuard'
import { RUNTIME_FILES, RUNTIME_VERSION, type BundledRuntimeFile } from './runtimeBundle'
import { SHADER_HEADERS, SHADER_HEADERS_DIR, SHADER_HEADERS_MARKER, SHADER_HEADERS_VERSION } from './shaderHeaders'

export type StoreEntry = { name: string; kind: 'file' | 'directory' }

export interface PublishStore {
  readonly label: string
  fileExists(path: string): Promise<boolean>
  dirExists(path: string): Promise<boolean>
  ensureDir(path: string): Promise<void>
  listEntries(path: string): Promise<StoreEntry[]>
  readText(path: string): Promise<string | null>
  readBytes(path: string): Promise<Uint8Array | null>
  readJson<T>(path: string): Promise<T | null>
  writeText(path: string, content: string): Promise<void>
  writeBytes(path: string, content: Uint8Array): Promise<void>
  writeJson(path: string, data: unknown): Promise<void>
  remove(path: string, recursive?: boolean): Promise<void>
  fileInfo(path: string): Promise<{ size: number; mtime: number } | null>
}

export interface RuntimeStatusCore {
  status: 'missing' | 'outdated' | 'ok' | 'invalid'
  message: string
  installedVersion?: string
  expectedVersion?: string
  /** 已安装版本比当前工具内置的更新：问题在调用方（网页/CLI）过旧，禁止引导 upgrade-runtime */
  installedNewer?: boolean
  installedDir?: string
  installedFiles?: string[]
  sourceFiles?: string[]
  missingFiles?: string[]
  extraFiles?: string[]
}

export type UpgradeRuntimeResult =
  | { ok: true; version: string; targetDir: string; copiedFiles: string[] }
  | { ok: false; code: 'RUNTIME_DOWNGRADE_BLOCKED'; error: string; userAction: string }

/** 语义化版本比较（x.y.z 数字段），返回 >0 / 0 / <0 */
export function compareVersions(a: string, b: string): number {
  const parse = (v: string) => v.trim().split('.').map(part => parseInt(part, 10))
  const pa = parse(a)
  const pb = parse(b)
  for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
    const diff = (pa[i] ?? 0) - (pb[i] ?? 0)
    if (diff) return diff
  }
  return 0
}

export interface PublishCoreResult {
  ok: boolean
  code?: 'RUNTIME_NOT_READY' | 'PUBLISHER_OUTDATED' | 'INVALID_WORKSPACE' | 'PUBLISH_FAILED'
  error?: string
  userAction?: string
  copiedAssets?: string[]
  copiedPages?: string[]
  copiedClientPages?: string[]
  copiedSoundsConfig?: boolean
  copiedConfig?: boolean
  cleanedLegacyFiles?: number
  /** 本次补进星火工程的 shader 头（相对 res/Shaders/BLGL）；已存在的不动 */
  installedShaderHeaders?: string[]
  warnings?: string[]
  targetDir?: string
  targetDirs?: { images?: string; clientPages?: string; clientSounds?: string }
  message?: string
}

export const PUBLISH_CONFIG_FILE = '.djui/publish.json'
const UI_LAYOUT_DIR = '.djui/layout'
const PROJECT_FILE = UI_LAYOUT_DIR + '/project.json'
const PAGES_DIR = UI_LAYOUT_DIR + '/pages'
const SOUNDS_FILE = UI_LAYOUT_DIR + '/sounds.json'
const SLICE_META_FILE = '.djui/slice-meta.json'
const STAR_LAYOUT_DIR = 'ui/djui'
const STAR_PROJECT_FILE = STAR_LAYOUT_DIR + '/project.json'
const STAR_PAGES_DIR = STAR_LAYOUT_DIR + '/pages'
const STAR_SOUNDS_FILE = STAR_LAYOUT_DIR + '/sounds.json'
const CLIENT_DJUI_DIR = 'ui/AppBundle/user_files/djui'
const CLIENT_PAGES_DIR = CLIENT_DJUI_DIR + '/pages'
const IMAGE_TARGET_DIR = 'ui/image/djui'
const MANIFEST_PATH = 'ui/.djui-publish-manifest.json'

function joinPath(...parts: string[]): string {
  return parts.filter(Boolean).join('/').replace(/\\/g, '/')
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function jsonEquals(a: unknown, b: unknown): boolean {
  return JSON.stringify(a) === JSON.stringify(b)
}

function minifyJsonText(raw: string): string {
  return JSON.stringify(JSON.parse(raw.replace(/^\uFEFF/, '')))
}

async function walkFiles(store: PublishStore, path: string): Promise<string[]> {
  if (!(await store.dirExists(path))) return []
  const result: string[] = []
  for (const entry of await store.listEntries(path)) {
    const child = joinPath(path, entry.name)
    if (entry.kind === 'directory') result.push(...await walkFiles(store, child))
    else result.push(child)
  }
  return result.sort((a, b) => a.localeCompare(b, 'zh-CN'))
}

/** 浏览器 File System Access API 逐文件核对/复制单次开销大，串行会随素材量线性变慢；Node 端并行 IO 同样受益 */
const MIRROR_CONCURRENCY = 8

async function runPool<T>(items: T[], limit: number, worker: (item: T) => Promise<void>): Promise<void> {
  let index = 0
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, async () => {
    while (index < items.length) await worker(items[index++])
  }))
}

async function mirrorDirectory(
  source: PublishStore,
  sourcePath: string,
  target: PublishStore,
  targetPath: string,
  transform?: (sourceFilePath: string, relativePath: string, data: Uint8Array) => Promise<Uint8Array> | Uint8Array,
  shouldSkip?: (relativePath: string, info: { size: number; mtime: number }) => Promise<boolean>,
  /** 相对路径的基准目录（顶层源目录）；递归进子目录时必须沿用，否则 shouldSkip/manifest 的键会错位 */
  basePath: string = sourcePath,
): Promise<{ copied: number; skipped: number; removed: number; total: number }> {
  const stats = { copied: 0, skipped: 0, removed: 0, total: 0 }
  await target.ensureDir(targetPath)
  const sourceEntries = await source.listEntries(sourcePath)
  const remaining = new Map((await target.listEntries(targetPath)).map(entry => [entry.name, entry]))
  const directories: StoreEntry[] = []
  const files: StoreEntry[] = []
  for (const entry of sourceEntries) {
    remaining.delete(entry.name)
    ;(entry.kind === 'directory' ? directories : files).push(entry)
  }

  await runPool(files, MIRROR_CONCURRENCY, async entry => {
    stats.total++
    const from = joinPath(sourcePath, entry.name)
    const to = joinPath(targetPath, entry.name)
    const relative = from.slice(basePath.length).replace(/^\//, '')
    const info = await source.fileInfo(from)
    if (info && shouldSkip && await shouldSkip(relative, info) && await target.fileExists(to)) {
      stats.skipped++
      return
    }
    const content = await source.readBytes(from)
    if (content === null) throw new Error(`无法读取发布源文件：${from}`)
    await target.writeBytes(to, transform ? await transform(from, relative, content) : content)
    stats.copied++
  })

  const nestedResults = await Promise.all(directories.map(directory =>
    mirrorDirectory(source, joinPath(sourcePath, directory.name), target, joinPath(targetPath, directory.name), transform, shouldSkip, basePath),
  ))
  for (const nested of nestedResults) {
    stats.copied += nested.copied; stats.skipped += nested.skipped; stats.removed += nested.removed; stats.total += nested.total
  }

  for (const entry of remaining.values()) {
    await target.remove(joinPath(targetPath, entry.name), entry.kind === 'directory')
    stats.removed++
  }
  return stats
}

async function collectFingerprints(store: PublishStore, dir: string): Promise<Record<string, [number, number]>> {
  const result: Record<string, [number, number]> = {}
  for (const file of await walkFiles(store, dir)) {
    const info = await store.fileInfo(file)
    if (!info) continue
    // mtime 统一取整毫秒：浏览器 lastModified 是整数、Node mtimeMs 是浮点，不归一则跨端指纹永不相等
    result[file.slice(dir.length).replace(/^\//, '')] = [info.size, Math.round(info.mtime)]
  }
  return result
}

export async function applyProjectPatchesCore(store: PublishStore): Promise<PatchRunResult> {
  const result: PatchRunResult = {
    ok: true, changed: false, warnings: [], blockers: [], patches: [],
    soundSetup: { status: 'missing-config', soundCount: 0, defaultButtonSoundId: null, missingButtonSounds: 0 },
  }
  const rawSound = await store.readJson<unknown>(SOUNDS_FILE)
  const hasSoundConfig = rawSound !== null
  const soundConfig: DjuiSoundConfig = rawSound === null ? getDefaultSoundConfig() : sanitizeSoundConfig(rawSound)
  if (rawSound !== null && !jsonEquals(rawSound, soundConfig)) {
    await store.writeJson(SOUNDS_FILE, soundConfig)
    result.changed = true
    result.patches.push({ id: 'sound-config-v2', changedFiles: [SOUNDS_FILE], message: '声音配置已升级到 v2' })
  }

  const pages = (await walkFiles(store, PAGES_DIR)).filter(file => file.toLowerCase().endsWith('.json'))
  const migratedAnchorFiles: string[] = []
  const patchedButtonFiles: string[] = []
  let missingButtonSounds = 0
  for (const file of pages) {
    const displayName = file.slice(PAGES_DIR.length + 1)
    const page = await store.readJson<unknown>(file)
    if (page === null) { result.blockers.push(`页面 JSON 读取失败：${displayName}`); continue }
    // 协议分流：Runtime 只认 v6（严格反序列化），发布器绝不改写页面协议结构。
    // 旧协议页面一律拒绝发布，由用户在编辑器中打开保存完成迁移。
    const protocolVersion = isRecord(page) && typeof page.protocolVersion === 'number' ? page.protocolVersion : null
    if (protocolVersion !== DJUI_PROTOCOL_VERSION) {
      result.blockers.push(
        `页面 ${displayName} 不是 v6 协议（protocolVersion=${protocolVersion ?? '缺失'}），发布器拒绝自动迁移；` +
        `请在 DJUI 编辑器打开并保存该页面完成 v6 迁移后再发布`,
      )
      continue
    }
    // v6 页面只做节点级语义补丁（锚点/音效），顶层协议字段原样保留
    const patch = patchPageNodeTree(page, soundConfig.defaultButtonSoundId)
    missingButtonSounds += patch.missingButtonSounds
    if (patch.changed) {
      await store.writeJson(file, page)
      result.changed = true
      if (patch.migratedAnchors > 0) migratedAnchorFiles.push(file)
      if (patch.patchedButtonSounds > 0) patchedButtonFiles.push(file)
    }
  }
  if (migratedAnchorFiles.length) result.patches.push({ id: 'page-anchor-v4', changedFiles: migratedAnchorFiles, message: `已迁移 ${migratedAnchorFiles.length} 个页面的旧锚点数据` })
  if (patchedButtonFiles.length) result.patches.push({ id: 'button-default-click-sound', changedFiles: patchedButtonFiles, message: `已为 ${patchedButtonFiles.length} 个页面补齐 Button 默认点击音效` })
  result.soundSetup = {
    status: !hasSoundConfig ? 'missing-config' : soundConfig.sounds.length === 0 ? 'no-sounds' : !soundConfig.defaultButtonSoundId ? 'missing-default' : 'ok',
    soundCount: soundConfig.sounds.length,
    defaultButtonSoundId: soundConfig.defaultButtonSoundId,
    missingButtonSounds,
  }
  return result
}

async function getSliceMeta(store: PublishStore): Promise<Record<string, { left: number; top: number; right: number; bottom: number }>> {
  const raw = await store.readJson<unknown>(SLICE_META_FILE)
  return isRecord(raw) ? raw as Record<string, { left: number; top: number; right: number; bottom: number }> : {}
}

function collectSoundRefs(node: unknown, refs: Set<string>): void {
  if (!isRecord(node)) return
  const djui = isRecord(node.djui) ? node.djui : null
  if (typeof djui?.clickSoundId === 'string' && djui.clickSoundId) refs.add(djui.clickSoundId)
  if (Array.isArray(node.children)) node.children.forEach(child => collectSoundRefs(child, refs))
}

export interface WorkspaceValidationIssue {
  /** 工作区内相对路径，如 .djui/layout/pages/main.json */
  file: string
  /** JSON 内部定位，如 $.root.children[0].appearance.sourceSize */
  path: string
  message: string
}

export interface WorkspaceValidationResult {
  ok: boolean
  issues: WorkspaceValidationIssue[]
  /** 不阻塞发布的提醒（音效引用对账、静态节点点击不可达等） */
  warnings: string[]
}

/** 工作区单页的静态点击不可达扫描结果 */
export interface StaticClickPageReport {
  /** 工作区内相对路径，如 .djui/layout/pages/main.json */
  file: string
  /** 展示名（去掉目录前缀的文件名），如 main.json */
  displayName: string
  /** 该页面内点击不可达的节点清单 */
  issues: StaticActionIssue[]
}

/**
 * 扫描工作区全部页面磁盘 JSON：收集「绑定动作但被设为静态」的节点（点击不可达）。
 * 纯读不写；发布前确认弹窗与 validateWorkspaceCore 的 warnings 共用本函数，规则单源。
 * 读取失败/坏 JSON 直接跳过——结构问题由 validateWorkspaceCore 的 issues 单独报告，不在这里重复。
 */
export async function collectStaticClickIssuesCore(store: PublishStore): Promise<StaticClickPageReport[]> {
  const reports: StaticClickPageReport[] = []
  if (!(await store.dirExists(PAGES_DIR))) return reports
  for (const file of (await walkFiles(store, PAGES_DIR)).filter(f => f.toLowerCase().endsWith('.json'))) {
    const raw = await store.readText(file)
    if (raw === null) continue
    let page: unknown
    try {
      page = JSON.parse(raw.replace(/^\uFEFF/, ''))
    } catch {
      continue
    }
    if (!isRecord(page)) continue
    const issues = findStaticActionIssues(page.root)
    if (issues.length > 0) reports.push({ file, displayName: file.slice(PAGES_DIR.length + 1), issues })
  }
  return reports
}

/**
 * 发布与本地自检（CLI validate）共用的结构校验关卡，纯读不写。
 * 规则唯一来源是 schemaV6 —— 与编辑器加载/保存拦截同一套。音效引用缺失只算警告：
 * 补丁只会写入经 sanitizeSoundConfig 校验的默认音效 ID，发布前对账的结果与补丁后一致。
 * 「绑定动作 + 静态」的点击不可达节点同样只算警告：结构合法但运行时点击无响应，由发布弹窗二次确认兜底。
 */
export async function validateWorkspaceCore(store: PublishStore): Promise<WorkspaceValidationResult> {
  const issues: WorkspaceValidationIssue[] = []
  if (!(await store.dirExists(UI_LAYOUT_DIR))) {
    issues.push({ file: UI_LAYOUT_DIR, path: '$', message: '工作区缺少 .djui/layout：工程未初始化，或旧工程尚未迁移；请先在 DJUI 网页打开工程完成初始化/同步' })
    return { ok: false, issues, warnings: [] }
  }

  const projectRaw = await store.readText(PROJECT_FILE)
  if (projectRaw === null) {
    issues.push({ file: PROJECT_FILE, path: '$', message: '缺少项目配置 project.json（或不可读取）' })
  } else {
    try {
      const inspected = inspectProjectV6(JSON.parse(projectRaw.replace(/^\uFEFF/, '')))
      if (!inspected.ok) for (const issue of inspected.issues) issues.push({ file: PROJECT_FILE, ...issue })
    } catch (error) {
      issues.push({ file: PROJECT_FILE, path: '$', message: `JSON 解析失败：${error instanceof Error ? error.message : String(error)}` })
    }
  }

  const soundIds = new Set(sanitizeSoundConfig(await store.readJson<unknown>(SOUNDS_FILE)).sounds.map(sound => sound.id))
  const refs = new Set<string>()
  if (!(await store.dirExists(PAGES_DIR))) issues.push({ file: PAGES_DIR, path: '$', message: '页面目录不存在' })
  for (const file of (await walkFiles(store, PAGES_DIR)).filter(file => file.toLowerCase().endsWith('.json'))) {
    const raw = await store.readText(file)
    if (raw === null) { issues.push({ file, path: '$', message: '页面 JSON 读取失败' }); continue }
    let page: unknown
    try {
      page = JSON.parse(raw.replace(/^\uFEFF/, ''))
    } catch (error) {
      issues.push({ file, path: '$', message: `JSON 解析失败：${error instanceof Error ? error.message : String(error)}` })
      continue
    }
    const inspected = inspectPageV6(page)
    if (!inspected.ok) for (const issue of inspected.issues) issues.push({ file, ...issue })
    if (isRecord(page)) collectSoundRefs(page.root, refs)
  }

  const warnings: string[] = []
  for (const ref of refs) if (!soundIds.has(ref)) warnings.push(`音效引用 ${ref} 在 sounds.json 中不存在`)
  for (const report of await collectStaticClickIssuesCore(store)) {
    warnings.push(formatStaticActionWarning(report.displayName, report.issues))
  }
  return { ok: issues.length === 0, issues, warnings }
}

/**
 * 旧版项目把 layout 留在星火工程；一旦用户触发脚本更新或发布，立即迁回工作区。
 * 这是幂等操作：工作区已有 project.json 时绝不覆盖编辑源。
 */
export async function migrateLegacyLayoutCore(workspace: PublishStore, star: PublishStore): Promise<{ migrated: boolean; pages: number; sounds: boolean }> {
  if (await workspace.fileExists(PROJECT_FILE) || !(await star.fileExists(STAR_PROJECT_FILE))) {
    return { migrated: false, pages: 0, sounds: false }
  }
  const project = await star.readBytes(STAR_PROJECT_FILE)
  if (project === null) throw new Error('旧版项目配置无法读取，无法迁移')
  await workspace.writeBytes(PROJECT_FILE, project)
  let pages = 0
  for (const file of await walkFiles(star, STAR_PAGES_DIR)) {
    if (!file.toLowerCase().endsWith('.json')) continue
    const data = await star.readBytes(file)
    if (data === null) throw new Error(`旧版页面无法读取：${file}`)
    await workspace.writeBytes(joinPath(PAGES_DIR, file.slice(STAR_PAGES_DIR.length).replace(/^\//, '')), data)
    pages++
  }
  let sounds = false
  const soundData = await star.readBytes(STAR_SOUNDS_FILE)
  if (soundData !== null) {
    await workspace.writeBytes(SOUNDS_FILE, soundData)
    sounds = true
  }
  return { migrated: true, pages, sounds }
}

export async function cleanupLegacyStarLayoutCore(
  workspace: PublishStore,
  star: PublishStore,
): Promise<{ removedFiles: number; removedDir: boolean; skippedUnknown: string[] }> {
  // 第一道安全闸：未确认工作区已有编辑源之前，绝不删星火工程的旧 ui/djui/
  if (!(await workspace.fileExists(PROJECT_FILE))) {
    return { removedFiles: 0, removedDir: false, skippedUnknown: [] }
  }
  if (!(await star.dirExists(STAR_LAYOUT_DIR))) {
    return { removedFiles: 0, removedDir: false, skippedUnknown: [] }
  }

  let removedFiles = 0
  const skippedUnknown: string[] = []

  if (await star.fileExists(STAR_PROJECT_FILE)) {
    await star.remove(STAR_PROJECT_FILE)
    removedFiles++
  }
  if (await star.fileExists(STAR_SOUNDS_FILE)) {
    await star.remove(STAR_SOUNDS_FILE)
    removedFiles++
  }

  const cleanupPagesDir = async (dir: string): Promise<void> => {
    for (const entry of await star.listEntries(dir)) {
      const childPath = joinPath(dir, entry.name)
      if (entry.kind === 'directory') {
        await cleanupPagesDir(childPath)
        if ((await star.listEntries(childPath)).length === 0) {
          await star.remove(childPath, true)
        }
      } else if (entry.name.toLowerCase().endsWith('.json')) {
        await star.remove(childPath)
        removedFiles++
      } else {
        skippedUnknown.push(childPath)
      }
    }
  }

  if (await star.dirExists(STAR_PAGES_DIR)) {
    await cleanupPagesDir(STAR_PAGES_DIR)
    if ((await star.listEntries(STAR_PAGES_DIR)).length === 0) {
      await star.remove(STAR_PAGES_DIR, true)
    }
  }

  let removedDir = false
  const remaining = await star.listEntries(STAR_LAYOUT_DIR)
  if (remaining.length === 0) {
    await star.remove(STAR_LAYOUT_DIR, true)
    removedDir = true
  } else {
    for (const entry of remaining) {
      const childPath = joinPath(STAR_LAYOUT_DIR, entry.name)
      if (childPath !== STAR_PAGES_DIR) skippedUnknown.push(childPath)
    }
  }

  return { removedFiles, removedDir, skippedUnknown }
}

export async function checkRuntimeCore(star: PublishStore): Promise<RuntimeStatusCore> {
  const runtimeDir = 'src/DjuiRuntime'
  if (!(await star.dirExists(runtimeDir))) return { status: 'missing', message: '未安装 Runtime' }
  const installedVersion = (await star.readText(runtimeDir + '/djui_version.txt'))?.trim() ?? 'unknown'
  const installedFiles = (await star.listEntries(runtimeDir))
    .filter(entry => entry.kind === 'file' && (entry.name.endsWith('.cs') || entry.name === 'AGENTS.md'))
    .map(entry => entry.name)
  const sourceFiles = RUNTIME_FILES.map(file => file.name)
  const missingFiles = sourceFiles.filter(file => !installedFiles.includes(file))
  const extraFiles = installedFiles.filter(file => !sourceFiles.includes(file))
  if (installedVersion === RUNTIME_VERSION && missingFiles.length === 0 && extraFiles.length === 0) {
    return { status: 'ok', message: 'Runtime 已就绪', installedVersion, expectedVersion: RUNTIME_VERSION }
  }
  if (compareVersions(installedVersion, RUNTIME_VERSION) > 0) {
    return {
      status: 'outdated', installedNewer: true,
      message: `星火工程 Runtime（${installedVersion}）比当前工具内置（${RUNTIME_VERSION}）更新，工具侧过旧`,
      installedVersion, expectedVersion: RUNTIME_VERSION, installedFiles, sourceFiles, missingFiles, extraFiles,
    }
  }
  return { status: 'outdated', message: 'Runtime 可升级', installedVersion, expectedVersion: RUNTIME_VERSION, installedFiles, sourceFiles, missingFiles, extraFiles }
}

export async function upgradeRuntimeCore(star: PublishStore, files: BundledRuntimeFile[] = RUNTIME_FILES): Promise<UpgradeRuntimeResult> {
  const dir = 'src/DjuiRuntime'
  const current = (await star.readText(dir + '/djui_version.txt'))?.trim()
  if (current && compareVersions(current, RUNTIME_VERSION) > 0) {
    return {
      ok: false, code: 'RUNTIME_DOWNGRADE_BLOCKED',
      error: `星火工程 Runtime 已是 ${current}，比当前工具内置的 ${RUNTIME_VERSION} 更新`,
      userAction: '禁止降级：请先在 DJUI 网页执行「检查工作区更新」同步脚本区，让本地发布器与 Runtime 同代后再操作。',
    }
  }
  await star.ensureDir(dir)
  for (const entry of await star.listEntries(dir)) if (entry.kind === 'file' && entry.name.endsWith('.cs')) await star.remove(joinPath(dir, entry.name))
  for (const file of files) await star.writeText(joinPath(dir, file.name), file.content)
  await star.writeText(joinPath(dir, 'djui_version.txt'), RUNTIME_VERSION)
  await star.writeText(joinPath(dir, 'README.md'), `# DJUI Runtime\n\nVersion: ${RUNTIME_VERSION}\n\nThis directory was auto-created by DJUI Editor.\nDo not edit manually - use DJUI Editor to update.\n`)
  return { ok: true, version: RUNTIME_VERSION, targetDir: dir, copiedFiles: files.map(file => file.name) }
}

/** 缺则补、有则不管：绝不覆盖已有头（可能是用户手放或自行改过的版本） */
export async function ensureShaderHeadersCore(star: PublishStore): Promise<string[]> {
  const installed: string[] = []
  for (const header of SHADER_HEADERS) {
    const target = joinPath(SHADER_HEADERS_DIR, header.path)
    if (await star.fileExists(target)) continue
    await star.ensureDir(target.slice(0, target.lastIndexOf('/')))
    await star.writeText(target, header.content)
    installed.push(header.path)
  }
  const marker = joinPath(SHADER_HEADERS_DIR, SHADER_HEADERS_MARKER)
  if (installed.length && !(await star.fileExists(marker))) {
    await star.writeText(marker, SHADER_HEADERS_VERSION + '\n')
  }
  return installed
}

export async function publishCore(workspace: PublishStore, star: PublishStore): Promise<PublishCoreResult> {
  await migrateLegacyLayoutCore(workspace, star)
  const runtime = await checkRuntimeCore(star)
  if (runtime.status !== 'ok') {
    if (runtime.installedNewer) return {
      ok: false, code: 'PUBLISHER_OUTDATED',
      error: `星火工程 Runtime 已是 ${runtime.installedVersion ?? '未知版本'}，比本发布器内置的 ${RUNTIME_VERSION} 更新`,
      userAction: '本地发布器过旧：请让用户在 DJUI 网页执行「检查工作区更新」同步脚本区后再发布。禁止执行 upgrade-runtime（会把 Runtime 降级）。',
    }
    return {
      ok: false, code: 'RUNTIME_NOT_READY', error: runtime.message,
      userAction: `DJUI Runtime 状态为 ${runtime.status}（已安装 ${runtime.installedVersion ?? '无'}，需要 ${runtime.expectedVersion ?? RUNTIME_VERSION}）。请询问用户是否允许执行 upgrade-runtime。`,
    }
  }
  // 结构校验关卡：先验证后打补丁，规则与编辑器加载/保存拦截同一套（schemaV6）
  const validation = await validateWorkspaceCore(workspace)
  if (!validation.ok) {
    return {
      ok: false, code: 'INVALID_WORKSPACE',
      error: ['工作区结构校验未通过，发布已阻止：', ...validation.issues.map(issue => `${issue.file}${issue.path}: ${issue.message}`)].join('\n'),
      userAction: '按 error 清单逐条修复后重试；可先在 UI 工作区执行 node 脚本区/djui-publish.mjs validate 自检。',
    }
  }
  const patches = await applyProjectPatchesCore(workspace)
  if (!patches.ok || patches.blockers.length) return { ok: false, code: 'INVALID_WORKSPACE', error: patches.blockers.join('\n') || '补丁应用失败' }
  if (!(await workspace.dirExists('成品素材'))) return { ok: false, code: 'INVALID_WORKSPACE', error: '成品素材目录不存在' }
  if (!(await workspace.dirExists(PAGES_DIR))) return { ok: false, code: 'INVALID_WORKSPACE', error: '页面目录不存在' }
  const projectData = await workspace.readText(PROJECT_FILE)
  if (!projectData) return { ok: false, code: 'INVALID_WORKSPACE', error: '缺少工作区 .djui/layout/project.json' }

  const prevManifest = await star.readJson<{ files?: Record<string, [number, number]> }>(MANIFEST_PATH) ?? {}
  const previousFiles = prevManifest.files ?? {}
  const assets = await mirrorDirectory(workspace, '成品素材', star, IMAGE_TARGET_DIR, undefined, async (relative, info) => {
    const previous = previousFiles[relative]
    // 两端都取整：兼容旧清单里的浮点 mtime（网页整数 ↔ CLI 浮点曾互不相等导致全量重拷）
    return !!previous && previous[0] === info.size && Math.round(previous[1]) === Math.round(info.mtime)
  })
  await star.writeJson(MANIFEST_PATH, { files: await collectFingerprints(workspace, '成品素材') })

  const warnings: string[] = []
  const sliceMeta = await getSliceMeta(workspace)
  const clientPagesExisted = await star.dirExists(CLIENT_PAGES_DIR)
  const clientPages = await mirrorDirectory(workspace, PAGES_DIR, star, CLIENT_PAGES_DIR, async (file, _relative, bytes) => {
    if (!file.toLowerCase().endsWith('.json')) return bytes
    const page = JSON.parse(new TextDecoder().decode(bytes))
    return new TextEncoder().encode(JSON.stringify(createRuntimePageSnapshot(page, sliceMeta)))
  })
  if (!clientPagesExisted) warnings.push(`目录 ${CLIENT_PAGES_DIR} 原本不存在，已自动创建（若这不是星火工程结构请检查）`)
  await star.writeText(CLIENT_DJUI_DIR + '/project.json', minifyJsonText(projectData))
  let copiedSoundsConfig = false
  const sounds = await workspace.readText(SOUNDS_FILE)
  if (sounds) {
    await star.writeText(CLIENT_DJUI_DIR + '/sounds.json', minifyJsonText(sounds))
    copiedSoundsConfig = true
  }
  // 必须先确认运行时目录全部写入成功，再安全清理残留的旧版 ui/djui/ 镜像
  const legacyCleanup = await cleanupLegacyStarLayoutCore(workspace, star)
  if (legacyCleanup.skippedUnknown.length > 0) {
    warnings.push(`星火工程旧目录 ${STAR_LAYOUT_DIR} 中存在非 DJUI 托管文件，已保留未删除：${legacyCleanup.skippedUnknown.join('、')}`)
  }
  const installedShaderHeaders = await ensureShaderHeadersCore(star)
  if (installedShaderHeaders.length) warnings.push(`已补充特效 shader 依赖的头文件 ${installedShaderHeaders.length} 个到 ${SHADER_HEADERS_DIR}（已有的不覆盖）`)
  warnings.push(...validation.warnings)
  const cleanupNote = legacyCleanup.removedFiles > 0 ? `；已自动清理旧版镜像 ${STAR_LAYOUT_DIR}（${legacyCleanup.removedFiles} 个文件）` : ''
  return {
    ok: true,
    installedShaderHeaders,
    copiedAssets: new Array(assets.total).fill(''), copiedPages: new Array(clientPages.total).fill(''), copiedClientPages: new Array(clientPages.total).fill(''),
    copiedSoundsConfig, copiedConfig: true, cleanedLegacyFiles: legacyCleanup.removedFiles, warnings,
    targetDir: IMAGE_TARGET_DIR,
    targetDirs: { images: IMAGE_TARGET_DIR, clientPages: CLIENT_PAGES_DIR, clientSounds: copiedSoundsConfig ? CLIENT_DJUI_DIR + '/sounds.json' : undefined },
    message: `发布完成：素材 ${assets.copied} 复制 / ${assets.skipped} 未变跳过 / ${assets.removed} 清理${cleanupNote}`,
  }
}
