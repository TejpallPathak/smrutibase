Test images for WebP thumbnails: `tests/probe/webp-thumbs-probe.mjs` and the compat suite.

They are copied unchanged from the `testdata` folder of golang.org/x/image v0.49.0 (BSD-3-Clause, Copyright 2009 The Go
Authors), whose WebP decoder PocketBase uses. Together they cover lossy (no filter, simple and normal loop filters), lossy
with an alpha channel, and lossless with every transform and 1 to 8 bits a pixel.
