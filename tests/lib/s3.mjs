// A small in-memory S3-compatible server for tests: path-style and virtual-host addressing, AWS Signature V4 checked on
// every request (a wrong key or signature gets S3's 403 error XML), ListObjectsV2 with paging, Get/Head (with Range),
// Put, Copy, Delete and multipart uploads. Every request is logged, so a probe can compare what two servers sent.
// Usage:
//   const s3 = await startS3({ buckets: ['files', 'backups'] });
//   ... settings: { endpoint: s3.url, region: s3.region, accessKey: s3.accessKey, secret: s3.secret, forcePathStyle: true }
//   s3.log, s3.keys('files'), s3.object('files', key), await s3.stop()
import { createHash, createHmac } from 'node:crypto';
import { createServer } from 'node:http';

const xmlEscape = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const awsEscape = (s) => Array.from(Buffer.from(s, 'utf8'))
  .map((b) => (/[A-Za-z0-9\-._~]/.test(String.fromCharCode(b)) ? String.fromCharCode(b) : '%' + b.toString(16).toUpperCase().padStart(2, '0')))
  .join('');
const hmac = (key, data) => createHmac('sha256', key).update(data).digest();
const sha256 = (data) => createHash('sha256').update(data).digest('hex');

export async function startS3({ accessKey = 'sbtestkey', secret = 'sbtestsecret', region = 'us-east-1', buckets = ['files'], pageCap = 1000 } = {}) {
  /** @type {Map<string, Map<string, {body: Buffer, type: string, meta: Record<string,string>, modified: Date, etag: string}>>} */
  const store = new Map(buckets.map((b) => [b, new Map()]));
  const uploads = new Map(); // uploadId -> { bucket, key, type, meta, parts: Map<number, Buffer> }
  const log = [];
  let nextUpload = 1;
  // down: every request gets a 503; cut: a download ends after half of its bytes, with a broken connection
  const state = { down: false, cut: false };

  const server = createServer(async (req, res) => {
    const chunks = [];
    for await (const c of req) chunks.push(c);
    const body = Buffer.concat(chunks);
    const entry = { method: req.method, url: req.url, headers: pickHeaders(req.headers), size: body.length };
    log.push(entry);
    const send = (status, headers = {}, out = '') => {
      entry.status = status;
      res.writeHead(status, headers);
      res.end(req.method === 'HEAD' ? undefined : out);
    };
    const error = (status, code, message) => send(status, { 'Content-Type': 'application/xml' },
      `<?xml version="1.0" encoding="UTF-8"?>\n<Error><Code>${code}</Code><Message>${xmlEscape(message)}</Message><RequestId>fake-request</RequestId></Error>`);

    try {
      const q = req.url.indexOf('?');
      const rawPath = q < 0 ? req.url : req.url.slice(0, q);
      const query = new URLSearchParams(q < 0 ? '' : req.url.slice(q + 1));
      // Virtual-host style: "<bucket>.<host>"; otherwise path style "/<bucket>/<key>".
      const host = String(req.headers.host ?? '').split(':')[0];
      const segments = rawPath.split('/').slice(1).map((s) => decodeURIComponent(s));
      let bucketName, key;
      const hostBucket = buckets.find((b) => host.startsWith(b + '.'));
      if (hostBucket) { bucketName = hostBucket; key = segments.join('/'); }
      else { bucketName = segments[0] ?? ''; key = segments.slice(1).join('/'); }
      entry.bucket = bucketName;
      entry.key = key;
      entry.query = Object.fromEntries(query);
      if (state.down) return error(503, 'ServiceUnavailable', 'Please reduce your request rate.');
      const auth = checkSignature(req, body);
      if (auth) return error(auth.status, auth.code, auth.message);
      const bucket = store.get(bucketName);
      if (!bucket) return error(404, 'NoSuchBucket', 'The specified bucket does not exist');

      if (key === '') {
        if (req.method !== 'GET' || query.get('list-type') !== '2') return error(405, 'MethodNotAllowed', 'The specified method is not allowed against this resource.');
        return list(bucket, bucketName, query, send);
      }

      if (req.method === 'POST' && query.has('uploads')) {
        const id = 'upload' + nextUpload++;
        uploads.set(id, { bucket: bucketName, key, type: req.headers['content-type'] ?? 'binary/octet-stream', meta: metaOf(req.headers), parts: new Map() });
        return send(200, { 'Content-Type': 'application/xml' },
          `<?xml version="1.0" encoding="UTF-8"?>\n<InitiateMultipartUploadResult><Bucket>${bucketName}</Bucket><Key>${xmlEscape(key)}</Key><UploadId>${id}</UploadId></InitiateMultipartUploadResult>`);
      }
      if (query.has('uploadId')) {
        const up = uploads.get(query.get('uploadId'));
        if (!up) return error(404, 'NoSuchUpload', 'The specified upload does not exist.');
        if (req.method === 'PUT') {
          up.parts.set(Number(query.get('partNumber')), body);
          return send(200, { ETag: `"${createHash('md5').update(body).digest('hex')}"` });
        }
        if (req.method === 'DELETE') { uploads.delete(query.get('uploadId')); return send(204); }
        if (req.method === 'POST') {
          const numbers = [...body.toString('utf8').matchAll(/<PartNumber>(\d+)<\/PartNumber>/g)].map((m) => Number(m[1]));
          const data = Buffer.concat(numbers.map((n) => up.parts.get(n) ?? Buffer.alloc(0)));
          put(bucket, key, data, up.type, up.meta);
          uploads.delete(query.get('uploadId'));
          return send(200, { 'Content-Type': 'application/xml' },
            `<?xml version="1.0" encoding="UTF-8"?>\n<CompleteMultipartUploadResult><Bucket>${bucketName}</Bucket><Key>${xmlEscape(key)}</Key><ETag>"${bucket.get(key).etag}"</ETag></CompleteMultipartUploadResult>`);
        }
      }

      if (req.method === 'PUT') {
        const copy = req.headers['x-amz-copy-source'];
        if (copy) {
          const [srcBucket, ...rest] = decodeURIComponent(String(copy)).replace(/^\//, '').split('/');
          const src = store.get(srcBucket)?.get(rest.join('/'));
          if (!src) return error(404, 'NoSuchKey', 'The specified key does not exist.');
          put(bucket, key, src.body, src.type, src.meta);
          return send(200, { 'Content-Type': 'application/xml' },
            `<?xml version="1.0" encoding="UTF-8"?>\n<CopyObjectResult><LastModified>${bucket.get(key).modified.toISOString()}</LastModified><ETag>"${bucket.get(key).etag}"</ETag></CopyObjectResult>`);
        }
        put(bucket, key, body, req.headers['content-type'] ?? 'binary/octet-stream', metaOf(req.headers));
        return send(200, { ETag: `"${bucket.get(key).etag}"` });
      }
      if (req.method === 'DELETE') { bucket.delete(key); return send(204); }
      if (req.method === 'GET' || req.method === 'HEAD') {
        const obj = bucket.get(key);
        if (!obj) return error(404, 'NoSuchKey', 'The specified key does not exist.');
        const headers = {
          'Content-Type': obj.type,
          'Last-Modified': obj.modified.toUTCString(),
          ETag: `"${obj.etag}"`,
          'Accept-Ranges': 'bytes',
          ...Object.fromEntries(Object.entries(obj.meta).map(([k, v]) => ['x-amz-meta-' + k, v])),
        };
        const range = /^bytes=(\d*)-(\d*)$/.exec(String(req.headers.range ?? ''));
        if (range && req.method === 'GET') {
          const size = obj.body.length;
          let start = range[1] === '' ? size - Number(range[2]) : Number(range[1]);
          let end = range[1] === '' || range[2] === '' ? size - 1 : Math.min(Number(range[2]), size - 1);
          if (start < 0) start = 0;
          if (start >= size) return error(416, 'InvalidRange', 'The requested range is not satisfiable');
          headers['Content-Range'] = `bytes ${start}-${end}/${size}`;
          headers['Content-Length'] = end - start + 1;
          return send(206, headers, obj.body.subarray(start, end + 1));
        }
        headers['Content-Length'] = obj.body.length;
        if (state.cut && req.method === 'GET') {
          entry.status = 200;
          res.writeHead(200, headers);
          return void res.write(obj.body.subarray(0, obj.body.length >> 1), () => res.destroy());
        }
        return send(200, headers, obj.body);
      }
      return error(405, 'MethodNotAllowed', 'The specified method is not allowed against this resource.');
    } catch (e) {
      return error(500, 'InternalError', String(e?.stack ?? e));
    }
  });

  function put(bucket, key, body, type, meta) {
    bucket.set(key, { body, type, meta, modified: new Date(Math.floor(Date.now() / 1000) * 1000), etag: createHash('md5').update(body).digest('hex') });
  }

  function list(bucket, bucketName, query, send) {
    const prefix = query.get('prefix') ?? '';
    const delimiter = query.get('delimiter') ?? '';
    const max = Math.min(Number(query.get('max-keys') ?? 1000) || 1000, pageCap);
    const after = query.get('continuation-token') ? Buffer.from(query.get('continuation-token'), 'base64url').toString('utf8') : (query.get('start-after') ?? '');
    const items = [];
    const prefixes = new Set();
    for (const key of [...bucket.keys()].sort()) {
      if (!key.startsWith(prefix) || key <= after) continue;
      if (delimiter) {
        const i = key.indexOf(delimiter, prefix.length);
        if (i >= 0) { prefixes.add(key.slice(0, i + delimiter.length)); continue; }
      }
      items.push(key);
    }
    const page = items.slice(0, max);
    const truncated = items.length > max;
    const next = truncated ? Buffer.from(page[page.length - 1], 'utf8').toString('base64url') : '';
    const contents = page.map((k) => {
      const o = bucket.get(k);
      return `<Contents><Key>${xmlEscape(k)}</Key><LastModified>${o.modified.toISOString()}</LastModified><ETag>&quot;${o.etag}&quot;</ETag><Size>${o.body.length}</Size><StorageClass>STANDARD</StorageClass></Contents>`;
    }).join('');
    const common = [...prefixes].map((p) => `<CommonPrefixes><Prefix>${xmlEscape(p)}</Prefix></CommonPrefixes>`).join('');
    send(200, { 'Content-Type': 'application/xml' },
      `<?xml version="1.0" encoding="UTF-8"?>\n<ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Name>${bucketName}</Name><Prefix>${xmlEscape(prefix)}</Prefix>`
      + `<KeyCount>${page.length}</KeyCount><MaxKeys>${max}</MaxKeys>${delimiter ? `<Delimiter>${xmlEscape(delimiter)}</Delimiter>` : ''}<IsTruncated>${truncated}</IsTruncated>`
      + (next ? `<NextContinuationToken>${next}</NextContinuationToken>` : '') + contents + common + '</ListBucketResult>');
  }

  // AWS Signature V4, checked the way S3 does: the canonical request is rebuilt from what arrived.
  function checkSignature(req, body) {
    const m = /^AWS4-HMAC-SHA256 Credential=([^/]+)\/(\d{8})\/([^/]+)\/s3\/aws4_request, ?SignedHeaders=([^,]+), ?Signature=([0-9a-f]{64})$/.exec(String(req.headers.authorization ?? ''));
    if (!m) return { status: 403, code: 'AccessDenied', message: 'Access Denied' };
    const [, key, date, reqRegion, signedHeaders, signature] = m;
    if (key !== accessKey) return { status: 403, code: 'InvalidAccessKeyId', message: 'The AWS Access Key Id you provided does not exist in our records.' };
    if (reqRegion !== region) return { status: 400, code: 'AuthorizationHeaderMalformed', message: `The authorization header is malformed; the region '${reqRegion}' is wrong; expecting '${region}'` };
    const amzDate = String(req.headers['x-amz-date'] ?? '');
    const payloadHash = String(req.headers['x-amz-content-sha256'] ?? '');
    if (payloadHash !== 'UNSIGNED-PAYLOAD' && payloadHash !== sha256(body))
      return { status: 400, code: 'XAmzContentSHA256Mismatch', message: "The provided 'x-amz-content-sha256' header does not match what was computed." };
    const q = req.url.indexOf('?');
    const rawPath = q < 0 ? req.url : req.url.slice(0, q);
    const canonicalQuery = (q < 0 ? '' : req.url.slice(q + 1)).split('&').filter(Boolean)
      .map((p) => { const i = p.indexOf('='); return [decodeURIComponent((i < 0 ? p : p.slice(0, i)).replace(/\+/g, ' ')), decodeURIComponent((i < 0 ? '' : p.slice(i + 1)).replace(/\+/g, ' '))]; })
      .map(([k, v]) => [awsEscape(k), awsEscape(v)])
      .sort((a, b) => (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : a[1] < b[1] ? -1 : a[1] > b[1] ? 1 : 0))
      .map(([k, v]) => `${k}=${v}`).join('&');
    const headerLines = signedHeaders.split(';').map((h) => `${h}:${String(req.headers[h] ?? '').trim().replace(/ +/g, ' ')}\n`).join('');
    const canonical = [req.method, rawPath, canonicalQuery, headerLines, signedHeaders, payloadHash].join('\n');
    const scope = `${date}/${region}/s3/aws4_request`;
    const toSign = ['AWS4-HMAC-SHA256', amzDate, scope, sha256(canonical)].join('\n');
    const signingKey = hmac(hmac(hmac(hmac('AWS4' + secret, date), region), 's3'), 'aws4_request');
    const expected = hmac(signingKey, toSign).toString('hex');
    if (expected !== signature) return { status: 403, code: 'SignatureDoesNotMatch', message: 'The request signature we calculated does not match the signature you provided. Check your key and signing method.' };
    return null;
  }

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  return {
    url: `http://127.0.0.1:${port}`,
    port, accessKey, secret, region, log, state,
    keys: (bucket) => [...(store.get(bucket)?.keys() ?? [])].sort(),
    object: (bucket, key) => store.get(bucket)?.get(key),
    clear: () => { for (const b of store.values()) b.clear(); log.length = 0; },
    stop: () => new Promise((resolve) => { server.closeAllConnections?.(); server.close(() => resolve()); }),
  };
}

function metaOf(headers) {
  return Object.fromEntries(Object.entries(headers).filter(([k]) => k.startsWith('x-amz-meta-')).map(([k, v]) => [k.slice(11), String(v)]));
}

// The request headers worth comparing between two clients (signatures, dates and user agents differ by design).
function pickHeaders(headers) {
  const out = {};
  for (const [k, v] of Object.entries(headers)) {
    if (k === 'content-type' || k === 'range' || k === 'x-amz-copy-source' || k === 'x-amz-content-sha256' || k === 'accept-encoding'
      || k === 'cache-control' || k === 'content-disposition' || k === 'content-md5' || k.startsWith('x-amz-meta-')) out[k] = v;
    if (k === 'authorization') out['signed-headers'] = /SignedHeaders=([^,]+)/.exec(String(v))?.[1];
  }
  return out;
}
