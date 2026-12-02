// Exclude patterns as devices apply them (ASync.Contracts' ExcludeRules, the engine's Glob): matched against "/"-separated paths
// relative to the folder root, ignoring case. No slash: that name at any depth (*.tmp, node_modules); with a slash: from the folder
// root (/Android, build/out); * and ? stay within one segment, ** spans segments; lines starting with # are comments. A directory
// that matches is skipped with everything inside it.

const escape = (c: string) => c.replace(/[.*+?^${}()|[\]\\/]/g, '\\$&')

function compile(pattern: string): RegExp {
  const anchored = pattern.includes('/')
  const p = pattern.replace(/^\/+|\/+$/g, '')
  let re = anchored ? '^' : '(^|/)'
  for (let i = 0; i < p.length; i++) {
    const c = p[i]
    if (c === '*' && p[i + 1] === '*') {
      re += '.*'
      i++
      if (p[i + 1] === '/') i++ // "**/" also matches zero segments
    } else if (c === '*') re += '[^/]*'
    else if (c === '?') re += '[^/]'
    else re += escape(c)
  }
  return new RegExp(re + '$', 'i')
}

export class ExcludeRules {
  private readonly patterns: { pattern: string; re: RegExp }[]

  constructor(patterns: string[]) {
    this.patterns = patterns.map(p => p.trim()).filter(p => p.length > 0 && !p.startsWith('#')).map(p => ({ pattern: p, re: compile(p) }))
  }

  /** The first pattern that matches the relative path, or null. */
  matchedBy(relative: string): string | null {
    return this.patterns.find(p => p.re.test(relative))?.pattern ?? null
  }
}

/** The pattern that ignores exactly one entry, from the folder root. Wildcards in names become "?", which matches them too. */
export const patternFor = (relative: string) => '/' + relative.split('/').filter(Boolean).join('/').replace(/\*/g, '?')

/** Patterns as the server keeps them: trimmed, no empty lines, no duplicates. */
export const cleanPatterns = (patterns: string[]) => [...new Set(patterns.map(p => p.trim()).filter(Boolean))]

export const samePattern = (a: string, b: string) => a.toLowerCase() === b.toLowerCase()
