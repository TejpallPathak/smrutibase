// What PocketBase's $mails, MailerMessage, $app.newMailClient() and the mailer hooks give a JS hook (B9 phase 2
// step 4), one line per case, so the outputs of PocketBase and SmrutiBase can be compared with diff. Each case is a
// function body run inside one route (new Function), in order. After each case come the lines the mailer hooks
// printed (each starts with "[mails]") and the messages the fake SMTP server received, masked: tokens, dates,
// Message-IDs and MIME boundaries are random, and mailyak writes the custom headers and the Message-ID in Go's map
// order, so they are sorted by name. The engines word "cannot read property" errors differently (masked; what the
// value was is printed by its own case).
// Usage: node tests/probe/mails-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/mails", (e) => {
  const code = e.requestInfo().body.code
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    let s
    try { s = JSON.stringify(v) } catch (err) { s = "(stringify: " + err + ")" }
    return typeof v + (Array.isArray(v) ? " array" : "") + " " + s
  }
  let out
  try {
    const fn = new Function("e", "show", code)
    const v = fn(e, show)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())

// Every mail: what the hook sees, then a change chosen by the subject.
onMailerSend((e) => {
  if ($app.store().get("mails.noHook")) {
    $app.store().remove("mails.noHook")
    return e.next()
  }
  if ($app.store().get("mails.kind")) {
    $app.store().remove("mails.kind")
    console.log("[mails] onMailerSend message " + (e.message === null ? "null" : typeof e.message) + " mailer " + typeof e.mailer)
    return
  }
  const m = e.message
  console.log("[mails] onMailerSend " + JSON.stringify({ from: m.from, to: m.to, cc: m.cc, bcc: m.bcc, subject: m.subject, headers: m.headers }) + " mailer.send " + typeof e.mailer.send)
  if (m.subject.includes("[skip]")) return
  if (m.subject.includes("[throw]")) throw new Error("onMailerSend failed")
  if (m.subject.includes("[change]")) {
    m.subject = m.subject + " (changed)"
    m.headers = { "X-Changed": "yes" }
    m.to = [{ address: "changed@example.test", name: "Changed" }]
  }
  if (m.subject.includes("[replace-plain]")) e.message = { from: m.from, to: [{ address: "plain@example.test" }], subject: "plain", html: "<p>plain</p>" }
  else if (m.subject.includes("[replace]")) e.message = new MailerMessage({ from: m.from, to: [{ address: "replaced@example.test" }], subject: "replaced", html: "<p>replaced</p>" })
  e.next()
})

// The auth emails: the record, the meta values and the message, then a change chosen by the meta.
const recordHook = (name) => (e) => {
  const meta = {}
  for (const k of Object.keys(e.meta).sort()) meta[k] = k === "token" ? "<token " + typeof e.meta[k] + ">" : e.meta[k]
  console.log("[mails] " + name + " record " + e.record.id + " " + e.record.email() + " meta " + JSON.stringify(meta) + " subject " + JSON.stringify(e.message.subject) + " to " + JSON.stringify(e.message.to) + " mailer.send " + typeof e.mailer.send)
  const info = String(e.meta.info ?? "")
  if (info.includes("skip")) return
  if (info.includes("throw")) throw new Error("record hook failed")
  if (info.includes("change")) e.message.subject += " (changed)"
  e.next()
}
onMailerRecordVerificationSend((e) => { const f = recordHook; f("onMailerRecordVerificationSend")(e) })
onMailerRecordPasswordResetSend((e) => { const f = recordHook; f("onMailerRecordPasswordResetSend")(e) })
onMailerRecordEmailChangeSend((e) => { const f = recordHook; f("onMailerRecordEmailChangeSend")(e) })
onMailerRecordOTPSend((e) => { const f = recordHook; f("onMailerRecordOTPSend")(e) })
onMailerRecordAuthAlertSend((e) => { const f = recordHook; f("onMailerRecordAuthAlertSend")(e) })
`;

// Handlers run isolated: recordHook isn't in scope inside them, so each handler defines it again.
const hooksFile = hooks.replaceAll('const f = recordHook; f(', `const f = ${hooks.slice(hooks.indexOf('(name) => (e) => {'), hooks.indexOf('\nonMailerRecordVerificationSend'))}; f(`);

const msg = 'new MailerMessage({ from: { address: "from@example.test", name: "From Name" }, to: [{ address: "to@example.test" }], subject: "Hello", html: "<p>Hi <b>there</b></p>" })';
const user = '$app.findRecordById("users", "mailsuser000001")';

// [label, function body, options]. A body that returns a string starting with "=" prints it as it is.
// options.reject sets the fake SMTP server's refusals for that case; options.smtp: false turns SMTP off for it.
const cases = [
  // ---- the objects themselves
  ['$mails functions', 'return "=" + Object.keys($mails).sort().map((k) => k + ":" + typeof $mails[k] + ":" + $mails[k].length).join(",")'],
  ['typeof MailerMessage', 'return "=" + typeof MailerMessage + " " + MailerMessage.length'],
  ['MailerMessage() without new', 'try { return MailerMessage({ subject: "x" }) } catch (err) { return "=" + err }'],
  ['new MailerMessage()', 'return new MailerMessage()'],
  ['new MailerMessage(null)', 'return new MailerMessage(null)'],
  ['new MailerMessage("x")', 'return new MailerMessage("x")'],
  ['new MailerMessage(5)', 'return new MailerMessage(5)'],
  ['new MailerMessage([1])', 'return new MailerMessage([1])'],
  ['a full message', 'return new MailerMessage({ from: { address: "a@example.test", name: "A" }, to: [{ address: "b@example.test" }, { address: "c@example.test", name: "C" }], cc: [{ address: "d@example.test" }], bcc: [{ address: "e@example.test" }], subject: "S", html: "<p>h</p>", text: "t", headers: { "X-A": "1" } })'],
  ['the fields of a message', 'const m = ' + msg + '; return [m.from.address, m.from.name, m.to.length, m.to[0].address, m.to[0].name, m.subject, m.html, m.text, m.headers, m.cc, m.bcc, m.attachments, m.inlineAttachments, typeof m.from, Array.isArray(m.to)]'],
  ['Go field names as keys', 'return new MailerMessage({ From: { Address: "a@example.test" }, Subject: "S", HTML: "<p>x</p>", Html: "<p>y</p>" })'],
  ['address keys in other forms', 'return new MailerMessage({ from: { Address: "a@example.test", Name: "N" }, to: [{ ADDRESS: "b@example.test" }, { address: "c@example.test", nope: 1 }] })'],
  ['an unknown key', 'return new MailerMessage({ subject: "S", nope: 1 })'],
  ['a string from', 'return new MailerMessage({ from: "a@example.test", subject: "S" })'],
  ['a string to', 'return new MailerMessage({ to: "b@example.test", subject: "S" })'],
  ['to of strings', 'return new MailerMessage({ to: ["b@example.test"], subject: "S" })'],
  ['a number address', 'return new MailerMessage({ to: [{ address: 5 }], subject: "S" })'],
  ['a number subject', 'return new MailerMessage({ subject: 5, html: true })'],
  ['an array subject', 'return new MailerMessage({ subject: ["x"] })'],
  ['null fields', 'return new MailerMessage({ to: null, subject: null, headers: null, from: null })'],
  ['header values of other types', 'const m = new MailerMessage({ headers: { a: 1, b: true, c: null, d: "x" } }); return "=" + JSON.stringify(m.headers, Object.keys(m.headers).sort())'],
  ['headers of a string', 'return new MailerMessage({ headers: "x", subject: "S" })'],
  ['setting fields', 'const m = new MailerMessage(); m.subject = "S"; m.html = "<b>x</b>"; m.from = { address: "a@example.test", name: "A" }; m.to = [{ address: "b@example.test" }]; m.headers = { "X-B": "2" }; return m'],
  ['setting a field of the wrong type', 'const m = new MailerMessage(); try { m.subject = 5; m.to = "x" } catch (err) { return "=" + err } return m'],
  ['changing a nested field', 'const m = ' + msg + '; m.from.name = "Changed"; m.to[0].address = "z@example.test"; m.headers = {}; m.headers["X-C"] = "3"; return m'],
  ['to.push', 'const m = ' + msg + '; try { m.to.push({ address: "p@example.test" }) } catch (err) { return "=" + err } return [m.to.length, m]'],
  ['an unknown property set later', 'const m = new MailerMessage(); try { m.nope = 1 } catch (err) { return "=" + err } return [m.nope, m]'],
  ['deleting a field', 'const m = new MailerMessage({ subject: "S", from: { address: "a@example.test" } }); const r = [delete m.subject, m.subject, delete m.from.address, m.from.address, delete m.nope]; try { (function () { "use strict"; delete m.subject })(); r.push("strict: ok") } catch (err) { r.push("strict: " + err) } r.push(Object.keys(m).join(",")); return "=" + JSON.stringify(r)'],
  ['a Date subject in the constructor', 'return new MailerMessage({ subject: new Date(Date.UTC(2020, 0, 2, 3, 4, 5)) }).subject'],
  ['assigning a partial address', 'const m = new MailerMessage({ from: { address: "a@example.test", name: "A" } }); m.from = { name: "X" }; return m.from'],
  ['assigning headers twice', 'const m = new MailerMessage(); m.headers = { a: "1" }; m.headers = { b: "2" }; return m.headers'],
  ['headers from an array', 'const h = new MailerMessage({ headers: ["x", "y"] }).headers; return Object.keys(h).sort().map((k) => k + "=" + h[k])'],
  ['to from an array-like object', 'return new MailerMessage({ to: { length: 2, 0: { address: "a@example.test" } } }).to'],
  ['to assigned an array-like object', 'const m = new MailerMessage(); m.to = { length: 1, 0: { address: "b@example.test" } }; return m.to'],
  ['the same objects each time', 'const m = new MailerMessage({ to: [{ address: "a@example.test" }] }); return [m.to === m.to, m.from === m.from, m.headers === m.headers, m.to[0] === m.to[0]]'],
  ['a header set on a new message', 'const m = new MailerMessage(); try { m.headers["X"] = "1" } catch (err) { return "=" + err } return m.headers'],
  ['to.push on a new message', 'const m = new MailerMessage(); m.to.push({ address: "a@example.test" }); return m.to'],
  ['to element operations', 'const m = new MailerMessage({ to: [{ address: "a@example.test" }, { address: "b@example.test" }] }); const r = [m.to.map((a) => a.address).join(",")]; m.to[0] = { address: "c@example.test" }; r.push(JSON.stringify(m.to)); try { m.to[3] = { address: "d@example.test" }; r.push("set 3: " + JSON.stringify(m.to)) } catch (err) { r.push("set 3: " + err) } try { m.to.length = 1; r.push("length 1: " + JSON.stringify(m.to)) } catch (err) { r.push("length: " + err) } try { r.push("pop: " + JSON.stringify(m.to.pop()) + " " + JSON.stringify(m.to)) } catch (err) { r.push("pop: " + err) } m.to = [{ address: "e@example.test" }, { address: "f@example.test" }]; try { r.push("delete: " + (delete m.to[0]) + " " + JSON.stringify(m.to)) } catch (err) { r.push("delete: " + err) } try { r.push("splice: " + JSON.stringify(m.to.splice(0, 1)) + " " + JSON.stringify(m.to)) } catch (err) { r.push("splice: " + err) } return r'],
  ['to keys and iteration', 'const m = new MailerMessage({ to: [{ address: "a@example.test" }, { address: "b@example.test", name: "B" }] }); return [Object.keys(m.to), [...m.to].map((a) => a.address), Array.isArray(m.to), m.to.length, typeof m.to[5], m.to.includes(m.to[0]), m.to.indexOf(m.to[1])]'],
  ['the keys and string forms', 'const m = new MailerMessage({ from: { address: "a@example.test", name: "A" }, to: [{ address: "b@example.test" }] }); return [Object.keys(m), Object.keys(m.from), typeof m.from.string, typeof m.from.string === "function" ? m.from.string() : null, String(m.from), "" + m.to, String(m.headers), String(m)]'],
  ['header operations', 'const m = new MailerMessage({ headers: { "X-A": "1", "X-B": "2" } }); const r = []; r.push(delete m.headers["X-A"]); r.push(Object.keys(m.headers).sort().join(",")); r.push("X-B" in m.headers, "X-A" in m.headers); m.headers.n = 5; m.headers.o = null; m.headers.p = { a: 1 }; r.push(JSON.stringify(m.headers, Object.keys(m.headers).sort())); return r'],
  ['assignments in strict mode', '"use strict"; const m = new MailerMessage(); const r = []; for (const [k, v] of [["to", "x"], ["to", ["x"]], ["to", [{ address: "a@example.test" }, 5]], ["from", "x"], ["headers", "x"], ["headers", { a: {} }], ["subject", {}], ["nope", 1], ["attachments", { a: "x" }], ["attachments", "x"]]) { try { m[k] = v; r.push(k + " ok") } catch (err) { r.push(k + ": " + err) } } try { m.from.nope = 1; r.push("from.nope ok") } catch (err) { r.push("from.nope: " + err) } try { m.to = [{ address: "a@example.test" }]; m.to[0] = "x"; r.push("to[0] ok") } catch (err) { r.push("to[0]: " + err) } r.push(JSON.stringify(m)); return r'],
  ['view assignments in strict mode', '"use strict"; const m = new MailerMessage({ to: [{ address: "a@example.test" }] }); const r = []; for (const f of [() => { m.to.foo = 1 }, () => { m.to.length = -1 }, () => { m.to.length = "x" }, () => { m.to.length = 3 }, () => { m.headers.a = {} }, () => { m.attachments.a = "x" }, () => { m.to[0].nope = 1 }, () => { m.to[0].address = {} }, () => { Object.defineProperty(m.to, "0", { value: { address: "z@example.test" } }) }, () => { m.from = new MailerMessage() }, () => { m.subject = Symbol("s") }]) { try { f(); r.push("ok") } catch (err) { r.push(String(err)) } } r.push(JSON.stringify(m)); return r'],
  ['view assignments in sloppy mode', 'const m = new MailerMessage({ to: [{ address: "a@example.test" }] }); const r = []; for (const f of [() => { m.to.foo = 1 }, () => { m.to.length = -1 }, () => { m.to.length = "x" }, () => { m.to.length = 3 }, () => { m.headers.a = {} }, () => { m.attachments.a = "x" }, () => { m.to[0].nope = 1 }, () => { m.to[0].address = {} }, () => { Object.defineProperty(m.to, "0", { value: { address: "z@example.test" } }) }, () => { m.from = new MailerMessage() }, () => { m.subject = Symbol("s") }]) { try { f(); r.push("ok") } catch (err) { r.push(String(err)) } } r.push(JSON.stringify(m)); return r'],
  ['attachments of other values', 'const r = []; for (const v of [{ a: "x" }, { a: null }, ["x"], 5]) { try { r.push(JSON.stringify(new MailerMessage({ attachments: v }).attachments)) } catch (err) { r.push(String(err)) } } return r'],
  ['instanceof and prototype', 'const m = new MailerMessage(); return [m instanceof MailerMessage, Object.getPrototypeOf(m) === MailerMessage.prototype]'],

  // ---- the mail client
  ['typeof $app.newMailClient()', 'const c = $app.newMailClient(); return [typeof c, typeof c.send, c.send.length]'],
  ['the SMTP client fields', 'const c = $app.newMailClient(); return [c.host, c.port, c.username, c.password, c.tls, c.authMethod, c.localName]'],
  ['the SMTP client as JSON', 'return $app.newMailClient()'],
  ['the mail client keys', 'const c = $app.newMailClient(); return [Object.keys(c), typeof c.onSend, typeof c.send]'],
  ['a detached send', 'const s = $app.newMailClient().send; s(' + msg + ')'],
  ['a client with another port', 'const c = $app.newMailClient(); c.port = 1; try { c.send(' + msg + ') } catch (err) { return "=" + err }'],
  ['send a plain object with a bad field', 'try { $app.newMailClient().send({ to: "x" }) } catch (err) { return "=" + err }'],
  ['send a plain object with a bad element', 'try { $app.newMailClient().send({ from: { address: "a@example.test" }, to: ["x"] }) } catch (err) { return "=" + err }'],
  ['send null without an onMailerSend handler', '$app.store().set("mails.noHook", true); $app.newMailClient().send(null); return "sent"'],
  ['send a message', '$app.newMailClient().send(' + msg + ')'],
  ['send a full message', '$app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test", name: "Sénder, A" }, to: [{ address: "b@example.test" }, { address: "c@example.test", name: "C" }], cc: [{ address: "d@example.test" }], bcc: [{ address: "e@example.test" }], subject: "Héllo ü", html: "<p>Hi</p>", text: "Plain text", headers: { "X-A": "ü 1" } }))'],
  ['what the hook sees for no message', '$app.store().set("mails.kind", true); $app.newMailClient().send(); return "sent"'],
  ['send with no message', 'try { $app.newMailClient().send() } catch (err) { return "=" + err }'],
  ['send null', 'try { $app.newMailClient().send(null) } catch (err) { return "=" + err }'],
  ['send a string', 'try { $app.newMailClient().send("x") } catch (err) { return "=" + err }'],
  ['send a plain object', 'try { $app.newMailClient().send({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "Plain object", html: "<p>x</p>" }) } catch (err) { return "=" + err }'],
  ['send without a recipient', 'try { $app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, subject: "S" })) } catch (err) { return "=" + err }'],
  ['send without a sender', 'try { $app.newMailClient().send(new MailerMessage({ to: [{ address: "b@example.test" }], subject: "S" })) } catch (err) { return "=" + err }'],
  ['send an empty message', 'try { $app.newMailClient().send(new MailerMessage()) } catch (err) { return "=" + err }'],
  ['send refused by the server', 'try { $app.newMailClient().send(' + msg + ') } catch (err) { return "=" + err }', { reject: { rcpt: '550 5.1.1 no such user' } }],
  ['send with SMTP off (sendmail)', 'try { $app.newMailClient().send(' + msg + ') } catch (err) { return "=" + err }', { smtp: false }],
  ['the sendmail client', 'const c = $app.newMailClient(); return [typeof c.send, c.host, JSON.stringify(c)]', { smtp: false }],
  ['onMailerSend changes the message', '$app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [change]", html: "<p>x</p>" }))'],
  ['onMailerSend replaces the message', '$app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [replace]", html: "<p>x</p>" }))'],
  ['onMailerSend replaces the message with a plain object', '$app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [replace-plain]", html: "<p>x</p>" }))'],
  ['onMailerSend skips e.next()', '$app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [skip]", html: "<p>x</p>" })); return "sent"'],
  ['onMailerSend throws', 'try { $app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [throw]", html: "<p>x</p>" })) } catch (err) { return "=" + err }'],
  ['the message after send', 'const m = new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "S [change]", html: "<p>x</p>" }); $app.newMailClient().send(m); return m'],

  // ---- $mails
  ['sendRecordVerification', 'return $mails.sendRecordVerification($app, ' + user + ')'],
  ['sendRecordPasswordReset', 'return $mails.sendRecordPasswordReset($app, ' + user + ')'],
  ['sendRecordChangeEmail', 'return $mails.sendRecordChangeEmail($app, ' + user + ', "new@example.test")'],
  ['sendRecordOTP without the OTP record', 'return $mails.sendRecordOTP($app, ' + user + ', "mailsotp0000001", "123456")'],
  ['sendRecordOTP with the OTP record', 'const otp = new Record($app.findCollectionByNameOrId("_otps")); otp.set("id", "mailsotp0000002"); otp.set("collectionRef", ' + user + '.collection().id); otp.set("recordRef", "mailsuser000001"); otp.set("password", "654321"); $app.save(otp); $mails.sendRecordOTP($app, ' + user + ', "mailsotp0000002", "654321"); return $app.findRecordById("_otps", "mailsotp0000002").getString("sentTo")'],
  ['sendRecordOTP again (sentTo kept)', '$mails.sendRecordOTP($app, ' + user + ', "mailsotp0000002", "654321"); return $app.findRecordById("_otps", "mailsotp0000002").getString("sentTo")'],
  ['sendRecordAuthAlert', 'return $mails.sendRecordAuthAlert($app, ' + user + ', "<b>Chrome</b> & Windows")'],
  ['sendRecordAuthAlert, the hook changes the subject', 'return $mails.sendRecordAuthAlert($app, ' + user + ', "change")'],
  ['sendRecordAuthAlert, the hook skips e.next()', 'return $mails.sendRecordAuthAlert($app, ' + user + ', "skip")'],
  ['sendRecordAuthAlert, the hook throws', 'try { $mails.sendRecordAuthAlert($app, ' + user + ', "throw") } catch (err) { return "=" + err }'],
  ['with e.app', 'return $mails.sendRecordVerification(e.app, ' + user + ')'],
  ['a superuser', 'return $mails.sendRecordPasswordReset($app, $app.findAuthRecordByEmail("_superusers", "mails-su@example.test"))'],
  ['a record without an email', 'try { $mails.sendRecordVerification($app, new Record($app.findCollectionByNameOrId("users"))); return "sent" } catch (err) { return "=" + err }'],
  ['a base record', 'try { $mails.sendRecordVerification($app, $app.findRecordById("mails_notes", "mailsnote000001")) } catch (err) { return "=" + err }'],
  ['a base record (OTP)', 'try { $mails.sendRecordOTP($app, $app.findRecordById("mails_notes", "mailsnote000001"), "x", "y"); return "sent" } catch (err) { return "=" + err }'],
  ['a base record (alert)', 'try { $mails.sendRecordAuthAlert($app, $app.findRecordById("mails_notes", "mailsnote000001"), "x"); return "sent" } catch (err) { return "=" + err }'],
  ['a new record', 'try { const r = new Record($app.findCollectionByNameOrId("users")); r.set("email", "unsaved@example.test"); $mails.sendRecordVerification($app, r); return "sent" } catch (err) { return "=" + err }'],
  ['no arguments', 'try { $mails.sendRecordVerification() } catch (err) { return "=" + err }'],
  ['no record', 'try { $mails.sendRecordVerification($app) } catch (err) { return "=" + err }'],
  ['a null app', 'try { $mails.sendRecordVerification(null, ' + user + ') } catch (err) { return "=" + err }'],
  ['a null record', 'try { $mails.sendRecordVerification($app, null) } catch (err) { return "=" + err }'],
  ['a string record', 'try { $mails.sendRecordVerification($app, "mailsuser000001") } catch (err) { return "=" + err }'],
  ['an object record', 'try { $mails.sendRecordVerification($app, { id: "mailsuser000001", email: "u1@example.test" }) } catch (err) { return "=" + err }'],
  ['a record as the app', 'try { $mails.sendRecordVerification(' + user + ', ' + user + ') } catch (err) { return "=" + err }'],
  ['an object as the app', 'try { $mails.sendRecordVerification({}, ' + user + ') } catch (err) { return "=" + err }'],
  ['a number as the new email', 'return $mails.sendRecordChangeEmail($app, ' + user + ', 5)'],
  ['no new email', 'return $mails.sendRecordChangeEmail($app, ' + user + ')'],
  ['an object as the OTP id', 'try { return $mails.sendRecordOTP($app, ' + user + ', {}, 5) } catch (err) { return "=" + err }'],
  ['no alert info', 'return $mails.sendRecordAuthAlert($app, ' + user + ')'],
  ['refused by the server', 'try { $mails.sendRecordVerification($app, ' + user + ') } catch (err) { return "=" + err }', { reject: { data: '554 5.6.0 rejected' } }],
  ['extra arguments', 'return $mails.sendRecordPasswordReset($app, ' + user + ', "x", 1)'],
];

// Same-length masks that keep quoted-printable soft line breaks ("=\r\n") where they are.
const SOFT = '\u0001';
const maskRuns = (text, re, ch) => text.replace(re, (m) => m.replace(/[^\u0001]/g, ch));
const FIXED_HEADERS = new Set(['From', 'MIME-Version', 'Date', 'Reply-To', 'Subject', 'To', 'CC', 'Content-Type']);
function mask(raw) {
  const cut = raw.indexOf('\r\n\r\n');
  const groups = [];
  for (const l of (cut < 0 ? raw : raw.slice(0, cut)).split('\r\n')) {
    if (/^[ \t]/.test(l) && groups.length) groups[groups.length - 1] += '\r\n' + l;
    else groups.push(l);
  }
  const nameOf = (g) => g.slice(0, g.indexOf(':'));
  const custom = groups.filter((g) => !FIXED_HEADERS.has(nameOf(g))).sort((a, b) => (nameOf(a) < nameOf(b) ? -1 : nameOf(a) > nameOf(b) ? 1 : 0));
  let next = 0;
  const head = groups.map((g) => (FIXED_HEADERS.has(nameOf(g)) ? g : custom[next++])).join('\r\n')
    .replace(/^Date: .*$/m, 'Date: <date>').replace(/^(Message-ID: <)[^@]+@/m, '$1<random>@');
  let t = head + (cut < 0 ? '' : raw.slice(cut)).replace(/=\r\n/g, SOFT);
  t = maskRuns(t, new RegExp(`e${SOFT}?y${SOFT}?J[A-Za-z0-9_\\-${SOFT}]+\\.[A-Za-z0-9_\\-${SOFT}]+\\.[A-Za-z0-9_\\-${SOFT}]+`, 'g'), 'T');
  const boundaries = [...new Set([...t.matchAll(/boundary="([0-9a-f]+)"/g)].map((m) => m[1]))];
  boundaries.forEach((b, i) => { t = t.split(b).join(`<boundary${i + 1}>`); });
  return t.replaceAll(SOFT, '=\r\n');
}

const dir = mkdtempSync(join(tmpdir(), `mails-probe-${kind}-`));
writeFileSync(join(dir, 'mails.pb.js'), hooksFile);
const smtp = await startSmtp({ username: 'mailer', password: 'mail-pass' });

try {
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    const smtpOn = { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'mailer', password: 'mail-pass' };
    await su.settings.update({
      meta: { appName: 'Mails Probe', appURL: 'http://app.example.test', senderName: 'Probe Sender', senderAddress: 'sender@example.test' },
      smtp: smtpOn,
    });
    await su.collection('users').create({ id: 'mailsuser000001', email: 'u1@example.test', password: 'Password-123', passwordConfirm: 'Password-123', name: 'User One' });
    await su.collection('_superusers').create({ id: 'mailssuper00001', email: 'mails-su@example.test', password: 'Password-123', passwordConfirm: 'Password-123' });
    await su.collections.create({ name: 'mails_notes', type: 'base', fields: [{ name: 'title', type: 'text' }] });
    await su.collection('mails_notes').create({ id: 'mailsnote000001', title: 'note' });

    for (const [label, code, options = {}] of cases) {
      smtp.clear();
      smtp.state.reject = options.reject ?? {};
      if (options.smtp === false) await su.settings.update({ smtp: { enabled: false } });
      const before = server.stdout().length;
      const res = await fetch(server.url + '/mails', {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: su.authStore.token },
        body: JSON.stringify({ code }),
      });
      const text = await res.text();
      let line;
      try {
        const j = JSON.parse(text);
        line = 'error' in j ? `error ${j.error}` : j.value;
      } catch {
        line = `${res.status} ${text}`;
      }
      console.log(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`.replaceAll(String(smtp.port), '<port>')
        .replace(/TypeError: [Cc]annot read property '([^']*)' of (?:undefined|null)/g, "TypeError: <cannot read property '$1'>"));
      await smtp.idle();
      await new Promise((r) => setTimeout(r, 150));
      for (const l of server.stdout().slice(before).replace(/\r/g, '').split('\n')) {
        if (l.includes('[mails]')) console.log('  ' + l.slice(l.indexOf('[mails]')).replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>'));
      }
      for (const m of smtp.messages) {
        console.log(`  envelope: mail=${m.from} rcpt=${m.to.join(',')}`);
        for (const l of mask(m.raw).split('\r\n')) console.log('  | ' + l);
      }
      if (options.smtp === false) await su.settings.update({ smtp: smtpOn });
    }
  } finally {
    await server.stop();
  }
} finally {
  await smtp.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
