// Downloads a file for the tools: tries again when the server is busy or the connection breaks (many CI jobs ask the same
// server at once), and gives up at once when the answer is a clear no, such as 404. Whoever calls it checks the file's
// hash: a wrong one is never tried again.
const WAITS = [2, 5, 10, 20, 30]; // seconds before each further try

/** @returns {Promise<Buffer>} */
export async function download(url, { waits = WAITS, limit = 180 } = {}) {
  for (let attempt = 0; ; attempt++) {
    let problem;
    try {
      const res = await fetch(url, { redirect: 'follow', signal: AbortSignal.timeout(limit * 1000) });
      if (res.ok) return Buffer.from(await res.arrayBuffer());
      problem = `HTTP ${res.status}`;
      await res.body?.cancel();
      if (res.status < 500 && res.status !== 408 && res.status !== 429) throw Object.assign(new Error(`${url}: ${problem}`), { final: true });
    } catch (err) {
      if (err.final) throw err;
      problem = `${err.message}${err.cause ? ` (${err.cause.code ?? err.cause.message})` : ''}`;
    }
    if (attempt === waits.length) throw new Error(`${url}: ${problem}, after ${attempt + 1} tries`);
    console.error(`${url}: ${problem}; again in ${waits[attempt]} s`);
    await new Promise((r) => setTimeout(r, waits[attempt] * 1000));
  }
}
