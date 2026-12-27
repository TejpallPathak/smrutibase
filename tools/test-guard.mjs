// Every change of the product comes with a test: when files of the server, the admin UI or the engine's glue changed and
// nothing in tests/ did, this fails, unless a reason is given. CI runs it on each pull request (the reason is a line
// "No test needed: <why>" in the pull request's text), tools/check.mjs --pr on the working tree.
// It also fails when git ignores a source file: such a file passes every test here and never reaches GitHub.
// Usage: node tools/test-guard.mjs [--base=origin/main] [--reason="No test needed: ..."] [--list]
//   In GitHub Actions it also writes `code` to GITHUB_OUTPUT: false when only documents and pictures changed.
import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' }).split('\n').filter(Boolean);
const base = arg('base') ?? 'origin/main';

// What this branch changed since it left the base, and what isn't committed yet.
const files = [...new Set([
  ...git('diff', '--name-only', `${base}...HEAD`), ...git('diff', '--name-only', 'HEAD'), ...git('ls-files', '--others', '--exclude-standard'),
])].sort();

// The skill for people who use SmrutiBase is code here: tests/skill runs its examples.
const isDocument = (f) => !f.startsWith('skills/') && (/\.(md|png|jpg|svg)$/.test(f) || f.startsWith('docs/') || f === 'LICENSE');
const isProduct = (f) => /^src\/.*\.(cs|ts|html|css|js)$/.test(f) && !/\/PublicAPI\.|\.d\.ts$/.test(f) || /^tools\/quickjs\/.*\.[ch]$/.test(f);
const isTest = (f) => f.startsWith('tests/') && !isDocument(f);

const code = files.some((f) => !isDocument(f)), product = files.filter(isProduct), tests = files.filter(isTest);
if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, `code=${code}\n`);
if (process.argv.includes('--list')) console.log(files.join('\n'));

// What git ignores, but for the folders and files that builds, tools and editors make.
const made = /(^|\/)(bin|obj|node_modules|dist|\.angular|\.vite|\.vs|\.idea|\.vscode|\.local|AdminUi|TestResults|artifacts)\/|^samples\/custom-server\/packages\/|^(sb|pb)_\w+\/|(^|\/)(CLAUDE\.local\.md|\.DS_Store|Thumbs\.db|desktop\.ini|\.env.*|\.npmrc|\.mcp\.json)$|^\.claude\/|\.(log|user|suo|swp|binlog|tsbuildinfo|zip|nupkg|db(-\w+)?|tar\.\w+)$/;
// matching: each file or folder that a line of .gitignore names, not the folder around it when that holds nothing else
const ignored = git('status', '--ignored=matching', '--porcelain').filter((l) => l.startsWith('!! ')).map((l) => l.slice(3).replaceAll('"', '')).filter((f) => !made.test(f));
if (ignored.length) {
  console.log(`test-guard: FAIL, git ignores files that no build makes, so they would be missing on GitHub:\n${ignored.map((f) => '  ' + f).join('\n')}\nChange .gitignore, or add the folder to the list in tools/test-guard.mjs.`);
  process.exit(1);
}

const reason = /^\s*No test needed:[ \t]*(\S.{9,})$/im.exec((arg('reason') ?? process.env.PR_BODY ?? '').replace(/<!--[\s\S]*?-->/g, ''))?.[1].trim();
if (!product.length) console.log(`test-guard: ${files.length} files changed, none of them in the product`);
else if (tests.length) console.log(`test-guard: ${product.length} product files and ${tests.length} test files changed`);
else if (reason) console.log(`test-guard: ${product.length} product files changed without a test, because: ${reason}`);
else {
  console.log(`test-guard: FAIL, ${product.length} product files changed and no test did:\n${product.slice(0, 20).map((f) => '  ' + f).join('\n')}\n` +
    'Add a test that fails without the change (docs/TESTING.md, "Which test for which change").\n' +
    'When none is possible, say why in the pull request\'s text, on a line of its own: "No test needed: <reason>".');
  process.exit(1);
}
