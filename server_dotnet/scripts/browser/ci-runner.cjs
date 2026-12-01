#!/usr/bin/env node
// Minimal Playwright executor for CI: `node ci-runner.cjs <script.cjs>` runs the script with the
// `playwright` package resolved from YF_PLAYWRIGHT_MODULES (a node_modules directory that holds it).
// It stands in for the local playwright-skill run.js that test-browser.py normally points at through
// YF_PLAYWRIGHT_RUNNER. It installs nothing and changes no settings.
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const script = process.argv[2];
const modules = process.env.YF_PLAYWRIGHT_MODULES;
if (!script || !fs.statSync(script, { throwIfNoEntry: false })?.isFile()) {
  console.error('Usage: node ci-runner.cjs <script.cjs>');
  process.exit(2);
}
if (!modules || !fs.statSync(path.join(modules, 'playwright'), { throwIfNoEntry: false })?.isDirectory()) {
  console.error('Set YF_PLAYWRIGHT_MODULES to a node_modules directory that contains playwright.');
  process.exit(2);
}

const nodePath = [modules, process.env.NODE_PATH].filter(Boolean).join(path.delimiter);
// stdin is inherited: browser-host.cjs shuts its browser down when the owning test run closes it.
const child = spawn(process.execPath, [path.resolve(script)], {
  stdio: 'inherit',
  env: { ...process.env, NODE_PATH: nodePath },
});
for (const signal of ['SIGTERM', 'SIGINT']) process.on(signal, () => child.kill(signal));
child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
