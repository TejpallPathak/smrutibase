// The HTML that goes into the rich text editor (rich-text.ts) by pasting, and the HTML that comes out of it.

const KEEP = new Set(['a', 'article', 'b', 'blockquote', 'br', 'caption', 'code', 'del', 'div', 'em', 'figcaption', 'figure', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
  'hr', 'i', 'img', 'ins', 'li', 'ol', 'p', 'pre', 'q', 's', 'section', 'strong', 'sub', 'sup', 'table', 'tbody', 'td', 'tfoot', 'th', 'thead', 'tr', 'u', 'ul']);
const DROP = new Set(['script', 'style', 'template', 'title', 'meta', 'link', 'noscript', 'iframe', 'object', 'embed']);
const ATTRIBUTES = new Set(['href', 'src', 'alt', 'title', 'width', 'height', 'colspan', 'rowspan', 'start', 'dir']);
const BLOCKS = new Set(['address', 'article', 'aside', 'blockquote', 'div', 'dl', 'figure', 'footer', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'header', 'hr', 'ol', 'p', 'pre', 'section', 'table', 'ul']);

export const escapeHtml = (s: string): string => s.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;').replaceAll('"', '&quot;');

/** An address for a link or a picture: a bare domain gets https, and one that would run code gives ''. */
export function safeAddress(typed: string): string {
  const s = typed.trim();
  if (/^(localhost|127(\.\d+){3})(:\d+)?([/?#].*)?$/i.test(s)) return `http://${s}`;
  if (/^[\w-]+(\.[\w-]+)+([/?#:].*)?$/.test(s)) return `https://${s}`;
  const scheme = /^([a-z][a-z0-9+.-]*):/i.exec(s.replace(/[\u0000-\u0020]/g, ''))?.[1].toLowerCase();
  return scheme && !['http', 'https', 'mailto', 'tel', 'blob'].includes(scheme) && !/^data:image\//i.test(s) ? '' : s;
}

/** Text copied from another page or program, without its colours, fonts, classes and scripts. */
export function cleanPasted(html: string): string {
  const doc = new DOMParser().parseFromString(html, 'text/html'); // runs and loads nothing
  const clean = (node: Element): void => {
    for (const child of [...node.children]) clean(child);
    if (DROP.has(node.localName)) { node.remove(); return; }
    const style = (node as HTMLElement).style;
    if (node.localName === 'span' && style) { // Google Docs and others mark bold and italic only by a style
      for (const [tag, on] of [['em', style.fontStyle === 'italic'], ['strong', style.fontWeight === 'bold' || Number(style.fontWeight) >= 600]] as const) {
        if (!on || !node.textContent?.trim()) continue;
        const mark = doc.createElement(tag);
        mark.append(...node.childNodes);
        node.append(mark);
      }
    }
    if (!KEEP.has(node.localName) || node.id.startsWith('docs-internal-guid')) { node.replaceWith(...node.childNodes); return; }
    for (const { name, value } of [...node.attributes]) {
      if (!ATTRIBUTES.has(name) || ((name === 'href' || name === 'src') && !safeAddress(value))) node.removeAttribute(name);
    }
  };
  for (const child of [...doc.body.children]) clean(child);
  const comments = doc.createTreeWalker(doc.body, NodeFilter.SHOW_COMMENT), found: Node[] = [];
  while (comments.nextNode()) found.push(comments.currentNode);
  for (const c of found) c.parentNode?.removeChild(c);
  return doc.body.innerHTML.trim();
}

/**
 * What the editor's page holds, as HTML to store. It works on a copy, so the browser's undo history stays whole, and puts
 * right what browsers leave behind: a list inside a paragraph, a list directly inside a list, a line break at the end.
 * `ownHost` takes this server's address out of links and pictures (the field's convertURLs option).
 */
export function tidy(body: HTMLElement, ownHost = ''): string {
  const copy = body.cloneNode(true) as HTMLElement;
  if (!copy.textContent?.trim() && !copy.querySelector('img, video, audio, iframe, table, hr, embed, object, svg, input')) return '';
  for (const p of copy.querySelectorAll('p')) {
    if (![...p.children].some((c) => BLOCKS.has(c.localName))) continue;
    const parts: Element[] = [];
    let run: Element | null = null;
    for (const node of [...p.childNodes]) {
      if (node.nodeType === 1 && BLOCKS.has((node as Element).localName)) { parts.push(node as Element); run = null; continue; }
      if (!run) { run = p.cloneNode(false) as Element; if (parts.length) run.removeAttribute('id'); parts.push(run); }
      run.append(node);
    }
    p.replaceWith(...parts.filter((x) => x.localName !== 'p' || x.textContent?.trim() || x.querySelector('img, video, audio')));
  }
  for (const end of copy.querySelectorAll('p > br:last-child, li > br:last-child, h1 > br:last-child, h2 > br:last-child, h3 > br:last-child, h4 > br:last-child, blockquote > br:last-child')) {
    const before = end.previousSibling;
    if (!end.nextSibling && before && before.nodeName !== 'BR') end.remove();
  }
  for (const list of copy.querySelectorAll('ul > ul, ul > ol, ol > ul, ol > ol')) {
    const before = list.previousElementSibling;
    if (before?.localName === 'li') before.append(list);
  }
  for (const font of copy.querySelectorAll('font[color]')) { // a colour chosen before typing
    if (font.attributes.length > 1) continue;
    const span = copy.ownerDocument.createElement('span');
    span.style.color = font.getAttribute('color')!;
    span.append(...font.childNodes);
    font.replaceWith(span);
  }
  // the empty lines that the editor keeps after a table, so that there is a place to go on
  const lines: Element[] = [];
  let last = copy.lastElementChild;
  for (; last?.localName === 'p' && last.innerHTML === '<br>'; last = last.previousElementSibling) lines.push(last);
  if (last?.localName === 'table') for (const line of lines) line.remove();
  if (ownHost) {
    for (const e of copy.querySelectorAll('[href], [src], [poster]')) {
      for (const name of ['href', 'src', 'poster']) {
        const value = e.getAttribute(name);
        if (value?.startsWith(ownHost + '/')) e.setAttribute(name, value.slice(ownHost.length));
      }
    }
  }
  return copy.innerHTML;
}

/** The words of a text, for a table's cell. */
export function plainText(html: string): string {
  if (!html.includes('<') && !html.includes('&')) return html;
  const { body } = new DOMParser().parseFromString(html.replace(/<(\/?(p|div|h[1-6]|li|ul|ol|table|tr|td|th|blockquote|pre|br|hr|section|article)\b)/gi, ' <$1'), 'text/html');
  for (const e of body.querySelectorAll('script, style, template')) e.remove();
  return (body.textContent ?? '').replace(/\s+/g, ' ').trim();
}
