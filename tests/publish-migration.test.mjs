import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const publisherScript = join(repoRoot, 'scripts', 'djui-publish.mjs')

function writeJson(filePath, data) {
  mkdirSync(dirname(filePath), { recursive: true })
  writeFileSync(filePath, JSON.stringify(data, null, 2), 'utf8')
}

function writeText(filePath, text) {
  mkdirSync(dirname(filePath), { recursive: true })
  writeFileSync(filePath, text, 'utf8')
}

function readJson(filePath) {
  return JSON.parse(readFileSync(filePath, 'utf8'))
}

function makeProject(overrides = {}) {
  return {
    protocolVersion: 6,
    schemaVersion: 1,
    orientation: 'portrait',
    canvas: {
      referenceWidth: 1080,
      referenceHeight: 2400,
      mode: 'Contain',
    },
    responsive: {
      wideRatio: 1.25,
    },
    defaultFont: null,
    retainedPages: [],
    poolCapacity: 2,
    ...overrides,
  }
}

function makeSounds(defaultButtonSoundId = 'sound_1') {
  return {
    version: 2,
    defaultButtonSoundId,
    sounds: [
      {
        id: defaultButtonSoundId,
        name: '确认按钮',
        gameDataPath: '',
        asset: 'sound/ui_confirm.ogg',
        category: 'UI',
        controlTypes: ['Button'],
      },
    ],
  }
}

function makePage(pageId, labelText = '标题', protocolVersion = 6) {
  return {
    protocolVersion,
    schemaVersion: 1,
    pageId,
    kind: 'window',
    window: {
      mode: 'fullscreen',
      transition: {
        open: null,
        close: null,
      },
    },
    root: {
      id: `${pageId}_root`,
      starType: 'Panel',
      children: [
        {
          id: `${pageId}_label`,
          starType: 'Label',
          children: [],
          name: '测试文本',
          basic: { visible: true },
          transform: { width: 400, height: 80, x: 0, y: 0, rotation: 0 },
          layout: {
            horizontalContentAlignment: 'Center',
            verticalContentAlignment: 'Center',
          },
          text: {
            text: labelText,
            fontSize: 36,
            textColor: '#FFFFFF',
          },
          anchor: { side: 'Center', target: 'parent' },
        },
      ],
      name: '根节点',
      basic: { visible: true },
      transform: { width: 1080, height: 2400, x: 0, y: 0, rotation: 0 },
      anchor: { side: 'None', target: 'screen' },
    },
  }
}

function runCli(workspace, args) {
  try {
    const stdout = execFileSync(process.execPath, [publisherScript, ...args, '--workspace', workspace, '--json'], {
      encoding: 'utf8',
    })
    return { status: 0, json: JSON.parse(stdout) }
  } catch (err) {
    const stdout = typeof err.stdout === 'string' ? err.stdout : String(err.stdout ?? '')
    return { status: err.status ?? 1, json: JSON.parse(stdout) }
  }
}

function withTempDirs(fn) {
  const root = mkdtempSync(join(tmpdir(), 'djui-pub-test-'))
  const ws = join(root, 'workspace')
  const star = join(root, 'star')
  mkdirSync(join(ws, '成品素材'), { recursive: true })
  mkdirSync(star, { recursive: true })
  try {
    assert.equal(runCli(ws, ['configure', '--star-project', star]).status, 0)
    assert.equal(runCli(ws, ['upgrade-runtime']).status, 0)
    fn({ root, ws, star })
  } finally {
    rmSync(root, { recursive: true, force: true })
  }
}

test('Case 1: new project publishes single minified runtime copy and preserves pretty workspace source', () => {
  withTempDirs(({ ws, star }) => {
    const wsProject = join(ws, '.djui', 'layout', 'project.json')
    const wsSounds = join(ws, '.djui', 'layout', 'sounds.json')
    const wsPage = join(ws, '.djui', 'layout', 'pages', 'main.json')
    writeJson(wsProject, makeProject())
    writeJson(wsSounds, makeSounds())
    writeJson(wsPage, makePage('main', '你好世界'))
    writeText(join(ws, '成品素材', 'icons', 'icon_a.png'), 'fake-png')

    const res = runCli(ws, ['publish'])
    assert.equal(res.status, 0)
    assert.equal(res.json.ok, true)
    assert.equal(res.json.cleanedLegacyFiles, 0)
    assert.equal(res.json.copiedPages.length, 1)
    assert.equal(res.json.copiedClientPages.length, 1)

    // 旧镜像目录绝不能被创建
    assert.equal(existsSync(join(star, 'ui', 'djui')), false)

    // 运行时目录均为合法紧凑 JSON
    const rtProjectPath = join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'project.json')
    const rtSoundsPath = join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'sounds.json')
    const rtPagePath = join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'pages', 'main.json')
    for (const [rtPath, srcPath] of [
      [rtProjectPath, wsProject],
      [rtSoundsPath, wsSounds],
      [rtPagePath, wsPage],
    ]) {
      assert.equal(existsSync(rtPath), true)
      const rtRaw = readFileSync(rtPath, 'utf8')
      const srcRaw = readFileSync(srcPath, 'utf8')
      assert.equal(rtRaw.includes('\n'), false, `${rtPath} should be minified`)
      assert.ok(rtRaw.length < srcRaw.length, `${rtPath} should be smaller than source`)
      assert.deepEqual(JSON.parse(rtRaw), JSON.parse(srcRaw))
    }

    // 工作区源文件保持可读美化格式
    assert.equal(readFileSync(wsPage, 'utf8').includes('\n'), true)
  })
})

test('Case 2: migrated project cleans stale ui/djui mirror safely and stays idempotent', () => {
  withTempDirs(({ ws, star }) => {
    writeJson(join(ws, '.djui', 'layout', 'project.json'), makeProject({ poolCapacity: 4 }))
    writeJson(join(ws, '.djui', 'layout', 'sounds.json'), makeSounds())
    writeJson(join(ws, '.djui', 'layout', 'pages', 'main.json'), makePage('main', '工作区新版'))

    // 星火工程残留旧版镜像（包括工作区已删除的页面）
    writeJson(join(star, 'ui', 'djui', 'project.json'), makeProject({ poolCapacity: 1 }))
    writeJson(join(star, 'ui', 'djui', 'sounds.json'), makeSounds('legacy_sound'))
    writeJson(join(star, 'ui', 'djui', 'pages', 'main.json'), makePage('main', '星火旧版'))
    writeJson(join(star, 'ui', 'djui', 'pages', 'deleted.json'), makePage('deleted', '已删页面'))

    const first = runCli(ws, ['publish'])
    assert.equal(first.status, 0)
    assert.equal(first.json.ok, true)
    assert.equal(first.json.cleanedLegacyFiles, 4)
    assert.equal(existsSync(join(star, 'ui', 'djui')), false)
    assert.match(first.json.message, /已自动清理旧版镜像/)

    // 工作区未被旧镜像覆盖
    assert.equal(readJson(join(ws, '.djui', 'layout', 'project.json')).poolCapacity, 4)
    assert.equal(readJson(join(ws, '.djui', 'layout', 'pages', 'main.json')).root.children[0].text.text, '工作区新版')

    // 运行时拿到的是工作区新版
    const rtPage = readJson(join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'pages', 'main.json'))
    assert.equal(rtPage.root.children[0].text.text, '工作区新版')
    assert.equal(existsSync(join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'pages', 'deleted.json')), false)

    // 第二次发布应完全幂等
    const second = runCli(ws, ['publish'])
    assert.equal(second.status, 0)
    assert.equal(second.json.ok, true)
    assert.equal(second.json.cleanedLegacyFiles, 0)
    assert.equal(second.json.warnings.length, 0)
  })
})

test('Case 3: unmigrated legacy project migrates to workspace first, writes minified runtime, then removes ui/djui', () => {
  withTempDirs(({ ws, star }) => {
    // 工作区没有 .djui/layout，布局源仅存在于 star/ui/djui
    writeJson(join(star, 'ui', 'djui', 'project.json'), makeProject({ poolCapacity: 3 }))
    writeJson(join(star, 'ui', 'djui', 'sounds.json'), makeSounds())
    writeJson(join(star, 'ui', 'djui', 'pages', 'legacy.json'), makePage('legacy', '从旧工程迁出'))

    const res = runCli(ws, ['publish'])
    assert.equal(res.status, 0)
    assert.equal(res.json.ok, true)
    assert.equal(res.json.cleanedLegacyFiles, 3)

    // 已迁入工作区
    assert.equal(existsSync(join(ws, '.djui', 'layout', 'project.json')), true)
    assert.equal(existsSync(join(ws, '.djui', 'layout', 'sounds.json')), true)
    assert.equal(readJson(join(ws, '.djui', 'layout', 'pages', 'legacy.json')).root.children[0].text.text, '从旧工程迁出')

    // 运行时紧凑输出
    const rtPath = join(star, 'ui', 'AppBundle', 'user_files', 'djui', 'pages', 'legacy.json')
    assert.equal(existsSync(rtPath), true)
    assert.equal(readFileSync(rtPath, 'utf8').includes('\n'), false)

    // 旧镜像目录已清理
    assert.equal(existsSync(join(star, 'ui', 'djui')), false)
  })
})

test('Case 4: unmigrated legacy project with pre-v6 page fails validation and preserves star/ui/djui intact', () => {
  withTempDirs(({ ws, star }) => {
    writeJson(join(star, 'ui', 'djui', 'project.json'), makeProject())
    writeJson(join(star, 'ui', 'djui', 'sounds.json'), makeSounds())
    const oldPagePath = join(star, 'ui', 'djui', 'pages', 'old.json')
    writeJson(oldPagePath, makePage('old', '旧协议页', 5))

    const res = runCli(ws, ['publish'])
    assert.notEqual(res.status, 0)
    assert.equal(res.json.ok, false)
    assert.equal(res.json.code, 'INVALID_WORKSPACE')

    // 校验失败时旧文件必须完好保留
    assert.equal(existsSync(oldPagePath), true)
    assert.equal(readJson(oldPagePath).protocolVersion, 5)
  })
})

test('Case 5: legacy ui/djui with custom non-managed files cleans only DJUI json files and warns', () => {
  withTempDirs(({ ws, star }) => {
    writeJson(join(ws, '.djui', 'layout', 'project.json'), makeProject())
    writeJson(join(ws, '.djui', 'layout', 'sounds.json'), makeSounds())
    writeJson(join(ws, '.djui', 'layout', 'pages', 'main.json'), makePage('main', '主界面'))

    writeJson(join(star, 'ui', 'djui', 'project.json'), makeProject())
    writeJson(join(star, 'ui', 'djui', 'sounds.json'), makeSounds())
    writeJson(join(star, 'ui', 'djui', 'pages', 'main.json'), makePage('main', '旧主界面'))
    writeText(join(star, 'ui', 'djui', 'custom_note.txt'), '用户手写备注')
    writeText(join(star, 'ui', 'djui', 'pages', 'keep.txt'), '非JSON文件')

    const res = runCli(ws, ['publish'])
    assert.equal(res.status, 0)
    assert.equal(res.json.ok, true)
    assert.equal(res.json.cleanedLegacyFiles, 3)

    // 托管 JSON 已清理
    assert.equal(existsSync(join(star, 'ui', 'djui', 'project.json')), false)
    assert.equal(existsSync(join(star, 'ui', 'djui', 'sounds.json')), false)
    assert.equal(existsSync(join(star, 'ui', 'djui', 'pages', 'main.json')), false)

    // 非托管文件完好保留
    assert.equal(readFileSync(join(star, 'ui', 'djui', 'custom_note.txt'), 'utf8'), '用户手写备注')
    assert.equal(readFileSync(join(star, 'ui', 'djui', 'pages', 'keep.txt'), 'utf8'), '非JSON文件')

    // 有明确警告
    assert.ok(
      res.json.warnings.some(w => w.includes('custom_note.txt') && w.includes('keep.txt')),
      `Expected warning mentioning preserved files, got: ${JSON.stringify(res.json.warnings)}`,
    )
  })
})
