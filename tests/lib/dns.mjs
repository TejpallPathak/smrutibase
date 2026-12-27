// On Linux, Go names the DNS server that said there is no such host. A computer can have several, and Go asks the next one
// when the first is slow, so which one is named depends on the network and is no difference between two programs.
export const anyDnsServer = (text) => text.replace(/(lookup \S+ on |Server\\*":\\*")(?:(?:\d+\.){3}\d+|\[[\da-f:]+\]):53\b/g, '$1DNS');
