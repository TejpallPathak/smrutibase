// A small SMTP server for tests: it never delivers anything. It speaks enough ESMTP for Go's net/smtp and SmrutiBase's
// port of it (EHLO/HELO, AUTH PLAIN and LOGIN, MAIL, RCPT, DATA with dot-unstuffing, RSET, NOOP, QUIT), records every
// command and reply, and keeps each message it accepts, so a test can read a token from an email and a probe can
// compare what two servers sent. No TLS: STARTTLS is never advertised.
// Usage:
//   const smtp = await startSmtp({ username: 'u', password: 'p' });
//   ... settings: { smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: 'u', password: 'p' } }
//   smtp.messages, smtp.log, await smtp.waitFor((m) => m.to.includes('a@b.c')), smtp.clear(), await smtp.stop()
// Switches: smtp.state.reject = { mail: '550 5.7.1 nope' } (or rcpt, data, auth, ehlo), smtp.state.extensions = [...].
import { createServer } from 'node:net';

export async function startSmtp({ username = '', password = '', name = 'smtp.test' } = {}) {
  const messages = [];
  const log = [];
  const waiters = [];
  const state = { reject: {}, extensions: ['8BITMIME', 'AUTH PLAIN LOGIN', 'SIZE 10240000'] };
  const sockets = new Set();

  const server = createServer((socket) => {
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
    socket.on('error', () => {});
    const session = { id: log.length, from: '', to: [], authed: false, helo: '', mailArgs: '' };
    let buffer = '';
    let mode = 'command'; // command | data | auth-login-user | auth-login-pass
    let data = [];
    let loginUser = '';
    const send = (line) => { log.push({ session: session.id, dir: 'S', line }); socket.write(line + '\r\n'); };
    const reject = (step) => state.reject[step];
    send(`220 ${name} ESMTP fake`);

    const onCommand = (line) => {
      log.push({ session: session.id, dir: 'C', line });
      const [verb, ...rest] = line.split(' ');
      const arg = rest.join(' ');
      switch (verb.toUpperCase()) {
        case 'EHLO': {
          if (reject('ehlo')) return send(reject('ehlo'));
          session.helo = arg;
          const ext = state.extensions;
          if (!ext.length) return send(`250 ${name}`);
          send(`250-${name}`);
          ext.forEach((e, i) => send(`${i === ext.length - 1 ? '250 ' : '250-'}${e}`));
          return;
        }
        case 'HELO':
          session.helo = arg;
          return send(`250 ${name}`);
        case 'AUTH': {
          if (reject('auth')) return send(reject('auth'));
          const [method, initial] = arg.split(' ');
          if (method.toUpperCase() === 'PLAIN') {
            const [, user, pass] = Buffer.from(initial ?? '', 'base64').toString().split('\0');
            return finishAuth(user, pass);
          }
          if (method.toUpperCase() === 'LOGIN') {
            mode = 'auth-login-user';
            return send('334 ' + Buffer.from('Username:').toString('base64'));
          }
          return send('504 5.5.4 Unrecognized authentication type');
        }
        case 'MAIL':
          if (reject('mail')) return send(reject('mail'));
          if (username && !session.authed) return send('530 5.7.0 Authentication required');
          session.mailArgs = arg;
          session.from = /FROM:<([^>]*)>/i.exec(arg)?.[1] ?? '';
          session.to = [];
          return send('250 2.1.0 Ok');
        case 'RCPT':
          if (reject('rcpt')) return send(reject('rcpt'));
          session.to.push(/TO:<([^>]*)>/i.exec(arg)?.[1] ?? '');
          return send('250 2.1.5 Ok');
        case 'DATA':
          if (reject('data')) return send(reject('data'));
          mode = 'data';
          data = [];
          return send('354 End data with <CR><LF>.<CR><LF>');
        case 'RSET':
          session.from = ''; session.to = [];
          return send('250 2.0.0 Ok');
        case 'NOOP':
          return send('250 2.0.0 Ok');
        case 'QUIT':
          send('221 2.0.0 Bye');
          return socket.end();
        default:
          return send('502 5.5.2 Error: command not recognized');
      }
    };

    const finishAuth = (user, pass) => {
      mode = 'command';
      if (user === username && pass === password) { session.authed = true; return send('235 2.7.0 Authentication successful'); }
      return send('535 5.7.8 Error: authentication failed');
    };

    socket.on('data', (chunk) => {
      buffer += chunk.toString('latin1');
      let at;
      while ((at = buffer.indexOf('\r\n')) >= 0) {
        const line = buffer.slice(0, at);
        buffer = buffer.slice(at + 2);
        if (mode === 'data') {
          if (line === '.') {
            mode = 'command';
            const raw = Buffer.from(data.join('\r\n') + '\r\n', 'latin1').toString('utf8');
            const message = { session: session.id, helo: session.helo, mailArgs: session.mailArgs, from: session.from, to: [...session.to], raw };
            messages.push(message);
            log.push({ session: session.id, dir: 'C', line: `<message: ${raw.length} bytes>` });
            send('250 2.0.0 Ok: queued');
            for (const w of [...waiters]) if (w.test(message)) { waiters.splice(waiters.indexOf(w), 1); w.resolve(message); }
          } else data.push(line.startsWith('.') ? line.slice(1) : line);
        } else if (mode === 'auth-login-user') {
          log.push({ session: session.id, dir: 'C', line: '<username>' });
          loginUser = Buffer.from(line, 'base64').toString();
          mode = 'auth-login-pass';
          send('334 ' + Buffer.from('Password:').toString('base64'));
        } else if (mode === 'auth-login-pass') {
          log.push({ session: session.id, dir: 'C', line: '<password>' });
          finishAuth(loginUser, Buffer.from(line, 'base64').toString());
        } else onCommand(line);
      }
    });
  });

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  return {
    host: '127.0.0.1', port, messages, log, state,
    /** Resolves with the first message (already received or arriving within the timeout) that matches. */
    waitFor(test, timeoutMs = 10_000) {
      const found = messages.find(test);
      if (found) return Promise.resolve(found);
      return new Promise((resolve, reject) => {
        const w = { test, resolve };
        waiters.push(w);
        setTimeout(() => { const i = waiters.indexOf(w); if (i >= 0) { waiters.splice(i, 1); reject(new Error('no matching email arrived')); } }, timeoutMs);
      });
    },
    /** Resolves once no client is connected (or after the timeout), so a printed exchange includes the QUIT reply. */
    async idle(timeoutMs = 3000) {
      const deadline = Date.now() + timeoutMs;
      while (sockets.size && Date.now() < deadline) await new Promise((r) => setTimeout(r, 20));
    },
    /**
     * Resolves once the send that a request started has ended on the server too. A server sets its "try again later"
     * guard only after its mail client is done, which is later than the moment the message arrives here.
     */
    async sent() {
      await this.idle();
      await new Promise((r) => setTimeout(r, 300));
    },
    clear() { messages.length = 0; log.length = 0; },
    async stop() {
      for (const s of sockets) s.destroy();
      await new Promise((resolve) => server.close(resolve));
    },
  };
}

/** Quoted-printable decoding of one MIME part's body (soft line breaks removed). */
export function decodeQp(text) {
  return Buffer.from(text.replace(/=\r\n/g, '').replace(/=([0-9A-F]{2})/g, (_, h) => String.fromCharCode(parseInt(h, 16))), 'latin1').toString('utf8');
}

/**
 * The decoded text/plain and text/html parts of a message from mailyak (multipart/alternative inside multipart/mixed). A
 * part ends at a line that starts with "--", but not at one that goes on after a soft line break ("="): a long line, such
 * as a link with a token, can break in front of a "--" of its own.
 */
export function mailParts(raw) {
  const parts = {};
  for (const m of raw.matchAll(/Content-Type: (text\/(?:plain|html)); charset=UTF-8\r\n(?:[^\r\n]+\r\n)*\r\n([\s\S]*?)(?<!=)\r\n--/g)) parts[m[1]] = decodeQp(m[2]);
  return parts;
}

/** The first JWT in a message's HTML part (the links in PocketBase's templates carry one). */
export function mailToken(raw) {
  return /eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+/.exec(mailParts(raw)['text/html'] ?? decodeQp(raw))?.[0] ?? null;
}
