import { readFile, readdir } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import { dirname, resolve } from 'node:path'
import { build } from 'esbuild'

const frontendRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const runtimeRoot = resolve(frontendRoot, '../../runtime')
const V5_REFLECTION_WHITELIST = new Set(['DjuiUiLoader.cs', 'DjuiWindowManager.cs'])

function stripCommentsPreservingLines(source) {
  let out = ''
  let i = 0
  const n = source.length
  while (i < n) {
    const ch = source[i]
    const next = source[i + 1]
    if (ch === '/' && next === '/') {
      while (i < n && source[i] !== '\n') {
        out += ' '
        i++
      }
      continue
    }
    if (ch === '/' && next === '*') {
      out += '  '
      i += 2
      while (i < n && !(source[i] === '*' && source[i + 1] === '/')) {
        out += source[i] === '\n' ? '\n' : ' '
        i++
      }
      if (i < n) {
        out += '  '
        i += 2
      }
      continue
    }
    if (ch === '@' && next === '"') {
      out += '@"'
      i += 2
      while (i < n) {
        out += source[i]
        if (source[i] === '"' && source[i + 1] === '"') {
          out += '"'
          i += 2
          continue
        }
        if (source[i] === '"') {
          i++
          break
        }
        i++
      }
      continue
    }
    if (ch === '"') {
      out += '"'
      i++
      while (i < n) {
        out += source[i]
        if (source[i] === '\\' && i + 1 < n) {
          out += source[i + 1]
          i += 2
          continue
        }
        if (source[i] === '"') {
          i++
          break
        }
        i++
      }
      continue
    }
    out += ch
    i++
  }
  return out
}

function lineNumberAt(text, index) {
  let line = 1
  for (let i = 0; i < index; i++) {
    if (text[i] === '\n') line++
  }
  return line
}

function extractCallArgs(text, openParenIndex) {
  let depth = 0
  let i = openParenIndex
  while (i < text.length) {
    const ch = text[i]
    if (ch === '(') depth++
    else if (ch === ')') {
      depth--
      if (depth === 0) return text.slice(openParenIndex + 1, i)
    }
    i++
  }
  return text.slice(openParenIndex + 1)
}

async function verifyRuntimeNoReflectionJson() {
  const entries = await readdir(runtimeRoot)
  const csFiles = entries.filter(f => f.endsWith('.cs')).sort()
  const violations = []

  for (const file of csFiles) {
    if (V5_REFLECTION_WHITELIST.has(file)) continue
    const raw = await readFile(resolve(runtimeRoot, file), 'utf8')
    const code = stripCommentsPreservingLines(raw)

    const genericRe = /JsonSerializer\s*\.\s*(Serialize|Deserialize)\s*</g
    let match
    while ((match = genericRe.exec(code)) !== null) {
      violations.push(`${file}:${lineNumberAt(code, match.index)} 禁止使用反射泛型重载 ${match[0]}`)
    }

    const callRe = /JsonSerializer\s*\.\s*(Serialize|Deserialize)\s*\(/g
    while ((match = callRe.exec(code)) !== null) {
      const openParen = match.index + match[0].length - 1
      const args = extractCallArgs(code, openParen)
      if (!args.includes('DjuiJsonContextV6') && !args.includes('DjuiAudioJsonContext')) {
        violations.push(`${file}:${lineNumberAt(code, match.index)} JsonSerializer.${match[1]} 未传入源生成上下文 (DjuiJsonContextV6 / DjuiAudioJsonContext)`)
      }
    }

    const unsafeRe = /\bUnsafe\s*\./g
    while ((match = unsafeRe.exec(code)) !== null) {
      violations.push(`${file}:${lineNumberAt(code, match.index)} 禁止在 runtime 中直接调用 Unsafe.*`)
    }
  }

  if (violations.length > 0) {
    console.error('[build-publisher] Runtime 静态门禁未通过:')
    for (const v of violations) console.error(`  - ${v}`)
    process.exit(1)
  }
}

await verifyRuntimeNoReflectionJson()

const rawPlugin = {
  name: 'raw-import',
  setup(buildApi) {
    buildApi.onResolve({ filter: /\?raw$/ }, args => ({ path: resolve(args.resolveDir, args.path.replace(/\?raw$/, '')), namespace: 'raw' }))
    buildApi.onLoad({ filter: /.*/, namespace: 'raw' }, async args => ({ contents: await readFile(args.path, 'utf8'), loader: 'text' }))
  },
}

await build({
  absWorkingDir: frontendRoot,
  entryPoints: ['src/cli/djui-publish.ts'],
  outfile: '../../scripts/djui-publish.mjs',
  bundle: true,
  format: 'esm',
  platform: 'node',
  target: 'node20',
  plugins: [rawPlugin],
  banner: { js: '// 此文件由 DJUI 构建生成；请勿在 UI 工作区手动编辑。' },
})
