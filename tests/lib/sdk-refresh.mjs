// Since 0.30 the SDK refreshes a sign-in by itself, 6 seconds before its token ends, or at once for a shorter one. In a
// test that is a request at a time of its own (D29), and its timer keeps the program alive for days: no timer here. A test
// about the refresh itself asks for it with `sdkRefresh(true)`.
let wanted = false;
export const sdkRefresh = (on) => { wanted = on; };

const wait = globalThis.setTimeout;
globalThis.setTimeout = Object.assign((run, ...rest) => {
  if (!String(run).includes('.authRefresh(')) return wait(run, ...rest);
  return wanted ? wait(run, ...rest).unref() : null;
}, wait);
