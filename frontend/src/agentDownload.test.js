// AG-6 part 2: "update available" only when both versions read and the server's is newer.
import { expect, it } from 'vitest'
import { agentInstallerHref, isNewerVersion } from './agentDownload'

it('compares dotted versions numerically, and never calls an unreadable one out of date', () => {
  expect(isNewerVersion('0.2.57', '0.2.9')).toBe(true)
  expect(isNewerVersion('0.10.0', '0.9.99')).toBe(true)
  expect(isNewerVersion('0.2.57', '0.2.57')).toBe(false)
  expect(isNewerVersion('0.2.56', '0.2.57')).toBe(false)
  // Exactly three parts, as the agent and the publish job: anything else is unreadable.
  expect(isNewerVersion('0.2.1', '0.2')).toBe(false)
  expect(isNewerVersion('0.2.1.0', '0.1.0')).toBe(false)
  expect(isNewerVersion('0.3.0', '0.2.0.5')).toBe(false)
  expect(isNewerVersion('0.3', '0.2.0')).toBe(false)
  expect(isNewerVersion('0.3.0', '0.2')).toBe(false)
  for (const bad of [null, undefined, '', 'v0.2.57', '0.2.57-beta', '0.2.57+abc', 57, '1']) {
    expect(isNewerVersion(bad, '0.1.0')).toBe(false)
    expect(isNewerVersion('9.9.9', bad)).toBe(false)
  }
  expect(agentInstallerHref('a b')).toBe('/download/gametracker-agent.exe?v=a%20b')
})
