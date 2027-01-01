// What the probe suite (run.mjs) needs to know about a probe. A probe that isn't here is run on both servers and must
// give the same lines. Every entry is a promise somebody has to defend: write why, and prefer a probe that masks or sorts
// what is random over an entry here.
//
//   seconds   how long it takes, to start the long ones first (10 when missing)
//   lines     the fewest lines it prints: a probe that stops early on both servers would otherwise look the same
//   why       why some lines differ; the exact lines are in known/<probe>.txt
//   random    lines PocketBase answers at random: only SmrutiBase's own is checked, against known/<probe>.txt
//   mask      [pattern, replacement] pairs for text that can't be the same (sizes, times)
//   anyOrder  lines whose JSON PocketBase writes from a Go map, in random order: compared with sorted keys (only for a
//             probe with more than a few of them, see MAX_REORDERED in run.mjs)
//   ignore    lines left out
//   check     runs on SmrutiBase alone and judges for itself (exit code 1); `args` are its arguments
//   alone     measures time or memory, so nothing else runs beside it
//   os        the only systems it runs on
//   limit     seconds before it is stopped (180)

const strictDelete = 'the engine words the error of a strict-mode delete itself (RESULTS §8)';
const goTrace = [/(\s|\\n)*goroutine \d+ \[running\].*?(?="|$)/g, '']; // the stack trace of a Go panic

export const expected = {
  'app-js': { seconds: 8, lines: 396, anyOrder: [/^(requestInfo \/ data|broker \/ subscriptions): /] },
  'api-preview': { seconds: 46, lines: 111, limit: 300 },
  'apple-secret': { seconds: 6, lines: 65 },
  'automigrate-fast': { check: true, seconds: 6, lines: 6, args: [] },
  'auth-options': { seconds: 9, lines: 212, anyOrder: [/^auth-methods with fields: /] },
  backups: { seconds: 16, lines: 48, mask: [[/"\d+ bytes"/, '"<size> bytes"']], why: ["PocketBase can't restore on Windows; SmrutiBase can"] },
  'backups-safety': { check: true, seconds: 13, lines: 55, args: [] },
  'backups-cron': { seconds: 91, ignore: [/^\d+s: /] }, // what it saw every 5 seconds; the RESULT line counts
  'backups-folder': { seconds: 72, lines: 40, why: ["PocketBase can't restore on Windows; SmrutiBase can"] },
  batch: {
    seconds: 6, lines: 50, anyOrder: [/^(success|expand on update|records after): /],
    mask: [[/\b[a-z0-9]{11}_[a-z0-9]{10}_<rand>/g, '<name>_<rand>']],
  },
  body: { seconds: 8, lines: 200 },
  'cli-flags': { seconds: 7, lines: 54 },
  'bytes-js': { seconds: 7, lines: 370 },
  'collection-case': { seconds: 7, lines: 65 },
  'collection-name': { seconds: 5, lines: 26 },
  'collections-edit': { seconds: 5, lines: 82 },
  'collections-import': { seconds: 9, lines: 64 },
  'collections-odd': { seconds: 7, lines: 69 },
  complete: { seconds: 1, lines: 127 },
  'concurrent-sign-ins': { seconds: 8, lines: 10 },
  'concurrent-collections': { check: true, seconds: 5, lines: 5, args: [] },
  'concurrent-updates': { check: true, seconds: 9, lines: 36 },
  cors: { seconds: 6, lines: 64 },
  crons: { seconds: 46, lines: 90 },
  dbx: { seconds: 10, lines: 293 },
  dev: { seconds: 33, lines: 163 },
  encryption: {
    seconds: 3, lines: 40, mask: [goTrace],
    why: ['a stored value too short to hold a nonce makes PocketBase panic; SmrutiBase stops with an error'],
  },
  'equality-js': {
    seconds: 6, lines: 275,
    why: [
      'comparing two objects for a Go map type with methods ends the request with a 500 in PocketBase (a Go panic); here they are not equal',
      'a list, a date or a rare part read twice from one object is a new object where goja keeps the first, and a list is the same one through two objects (RESULTS §8)',
    ],
  },
  expand: { seconds: 10, lines: 190 },
  'extras-js': { seconds: 10, lines: 305 },
  'field-checks': { seconds: 6, lines: 184 },
  'field-values': { seconds: 6, lines: 288 },
  'file-types': { seconds: 12, lines: 2214 },
  'file-ids': { seconds: 13, lines: 58 },
  fields: { seconds: 2, lines: 137 },
  files: { seconds: 6, lines: 217, mask: [[/("content-type":"image\/(?:png|jpeg)".*"content-length":)"\d+"(.*"body":"(?:png|jpe?g) )/, '$1"<size>"$2'], [/^(png thumb HEAD: .*"content-length":)"\d+"/, '$1"<size>"']] },
  'filesystem-js': { seconds: 8, lines: 122, why: ["a struct's []byte field is a copy (RESULTS §8)"] },
  'form-body': {
    seconds: 9, lines: 130, mask: [goTrace],
    why: ['a form never opens a collection rule it does not send: PocketBase makes a locked rule public there', 'a plain "fields" and a @jsonPayload of null make PocketBase panic; SmrutiBase ignores them'],
  },
  'forms-js': { seconds: 10, lines: 38 },
  geopoint: {
    seconds: 5, lines: 45, random: [/^(string number lon|lat then bad lon|whole field = text|sort by lon):/],
    why: ["PocketBase reads the point's keys in Go's random map order, so a bad longitude comes before or after the latitude"],
  },
  'go-texts-js': { seconds: 6, lines: 609, why: ['a number set in a date field that gives a year past 9999 shows as no date; PocketBase shows it until the record is read again'] },
  'hook-answers-js': { seconds: 10, lines: 181 },
  'hook-events-js': {
    seconds: 34, lines: 137,
    why: [
      'PocketBase keeps what a hook changes in the collection of a view request, for every later request too',
      "after a one-time password for a record that can't be stored, PocketBase answers with changes it didn't store and with a token that is refused (RESULTS §8)",
    ],
  },
  'hook-requests-js': {
    seconds: 9, lines: 97,
    why: ['HTTP allows no body with a 205, and PocketBase sends one', 'a header with a NUL gets a space for it, and a Content-Type with letters that are not ASCII is refused', 'the type of an answer after writeHeader(204), and the length of a HEAD answer, are there'],
  },
  'hook-order': { seconds: 32, lines: 318 },
  'http-js': { seconds: 27, lines: 855, why: [strictDelete] },
  installer: { seconds: 30, lines: 34 },
  'js-depth': { check: true, seconds: 6, args: ['sb', '--least=250'] },
  'js-nesting': { seconds: 10, lines: 44, random: [/^e\.json\((10001|cycle|list cycle|NaN|func|1000[12] with \{\} inside)\) -> /], why: ['an e.json that fails sends none of the JSON; PocketBase sends the start of it now and then'] },
  'json-body': { seconds: 12, lines: 512, why: ['a body of null is an empty body in e.requestInfo()', "PocketBase's encoder fails on a list or a realtime event with a value 9,998 levels deep or deeper"] },
  'json-text': { seconds: 9, lines: 58 },
  'locale-compare-js': { seconds: 6, lines: 1453 },
  'json-values-js': { seconds: 12, lines: 415, why: ['JSON.stringify(record) in a hook writes the numbers of a json field as JavaScript does: 1.0 is 1'] },
  'keys-js': {
    seconds: 6, lines: 364,
    why: ["a list's methods, a rule and a record's prototype aren't shown as goja shows them (RESULTS §8)", 'rare members of Go\'s own types that SmrutiBase has no counterpart for: a server\'s TLS settings, reflect.Type, a query\'s log functions'],
  },
  'look-path-js': { seconds: 9, lines: 170 },
  'log-queue': { check: true, seconds: 25, args: ['sb', '20000'], alone: true },
  mail: { seconds: 23, lines: 2466 },
  memory: { check: true, seconds: 40, lines: 8, alone: true, args: ['sb', '--seconds=6', '--rounds=4'] },
  'mails-js': { seconds: 24, lines: 2766, why: [strictDelete] },
  'flags-js': { seconds: 5, lines: 7000 },
  'members-js': { seconds: 12, lines: 349 },
  'models-js': { seconds: 10, lines: 8000 },
  'go-templates-js': { seconds: 10, lines: 8000 },
  'structs-js': { seconds: 10, lines: 1200 },
  'command-js': { seconds: 4, lines: 180 },
  'dates-js': { seconds: 5, lines: 1500 },
  'dynamic-model-js': { seconds: 8, lines: 1700, why: ['reverse() of the rows of arrayOf(model): PocketBase gives one row twice and loses another (goja swaps two views of the same places); SmrutiBase reverses them'] },
  'http-answers-js': { seconds: 10, lines: 2200 },
  'smtp-answers': { seconds: 20, lines: 1400, why: ["a mail server's extensions count in any letter case, as RFC 5321 wants; Go knows only capitals and then sends without STARTTLS"] },
  oauth2: { seconds: 31, lines: 940 },
  'buffers-js': { seconds: 4, lines: 400, why: ["toString and toBytes of a value that Go can't write as JSON (NaN) give nothing; PocketBase gives the part before it"] },
  'exports-js': {
    seconds: 8, lines: 1400,
    why: [
      'the engines word their own errors differently',
      "toString of a value that Go can't write as JSON (NaN, an object with a span of time) gives nothing; PocketBase gives the part before it",
      'a time past the year 9999 in a date field shows as no date at once (RESULTS §8)',
    ],
  },
  'os-cmd-js': { seconds: 15, lines: 230 },
  'os-file-js': { seconds: 6, lines: 2000 },
  'os-root-js': { seconds: 8, lines: 1300 },
  'os-js': {
    seconds: 7, lines: 100,
    mask: [
      [/^((?:stat time|modTime): object array \[.*,)[23]\d(,|\])/, '$1<length>$2'], // the zeros a time's nanoseconds end in are left out (22 letters without any, in UTC)
      // sys() of a FileInfo: null in SmrutiBase off Windows (RESULTS §8), Go's Stat_t in PocketBase, whose fields differ by system and CPU
      ...(process.platform === 'win32' ? [] : [[/^(stat file: .*"object","object",)(?:\[[^\]]*\]|"null")/, '$1<sys>']]),
    ],
  },
  'mail-values': { seconds: 5, lines: 256 },
  'rule-bodies': { seconds: 10, lines: 222 },
  'tokens-devices': { seconds: 6, lines: 54 },
  'otp-mfa': { seconds: 22, lines: 108 },
  'png-thumbs': { seconds: 6, lines: 24, mask: [[/ bytes=\d+/, '']], ignore: [/^(total bytes|first requests)/] },
  'public-files': { seconds: 5, lines: 34, why: ['Go reads content types from the Windows registry, which can name JavaScript differently'] },
  'pocketbase-data': { check: true, seconds: 17, lines: 14, args: [] },
  'quoted-printable': { seconds: 5, lines: 267 },
  'rare-js': { seconds: 4, lines: 708 },
  ratelimit: { seconds: 17, lines: 96 },
  'realtime-auth': { seconds: 10, lines: 36 },
  regex: { seconds: 6, lines: 172 },
  'request-js': { seconds: 5, lines: 82 },
  'png-files-js': { seconds: 16, lines: 2672 },
  'record-values-js': { seconds: 8, lines: 257 },
  'record-bodies': { seconds: 14, lines: 237 },
  'request-log': { seconds: 33, lines: 547 },
  connections: { seconds: 12, lines: 72 },
  'waiting-hooks': { check: true, seconds: 8, lines: 7, args: [] },
  'request-paths': { seconds: 9, lines: 129 },
  rules: { seconds: 7, lines: 204, anyOrder: [/^event payload expand\+fields: /] },
  s3: { seconds: 11, lines: 160, mask: [[/(PUT backups\/.* )size=\d+/, '$1size=<size>']] },
  security: { seconds: 9, lines: 416 },
  settings: { seconds: 6, lines: 554 },
  'settings-edge': { seconds: 20, lines: 88, mask: [[/"execTime":[\d.e-]+/g, '"execTime":0']], why: ['a body of null makes PocketBase panic; SmrutiBase changes nothing'] },
  'slow-reads': { check: true, seconds: 12, alone: true, args: ['sb', '--most=50'] },
  'storage-js': { seconds: 5, lines: 330 },
  'superuser-tools': {
    seconds: 16, lines: 163, anyOrder: [/^dry with \?fields: /],
    why: ['a transaction the SQL console leaves open is rolled back; PocketBase leaves it on a pooled connection, which reads old data'],
  },
  'system-tables': { check: true, seconds: 15, lines: 25, args: [] },
  'template-js': { seconds: 6, lines: 32 },
  terminate: { seconds: 8, lines: 40 },
  'truncate-scaffolds': { seconds: 10, lines: 44 },
  types: { check: true, seconds: 10, args: ['--listed'] },
  update: { check: true, seconds: 12, lines: 40, args: [] },
  'values-js': { seconds: 5, lines: 409 },
  views: { seconds: 6, lines: 78, anyOrder: [/^list join expand: /] },
  'vm-memory': { check: true, seconds: 30, args: ['sb', '4000', '--most=30'] },
  'webp-thumbs': { seconds: 28, lines: 540, ignore: [/^(pb|sb): first requests/] },
  'write-group': { check: true, seconds: 15, lines: 9 },
  'zones-js': { seconds: 7, lines: 2345 },
};
