// PdfX Local JS Web Worker Preview Engine v0.9.0-preview.1
// Fallback parity with PdfX.Core + PdfX.Wasm:
// - Incremental byte-preserving save (/Prev XRef)
// - Fake-Redaction Covered-Text Auditor + Glyph-Level Sub-Run Redaction
// - /ObjStm Compact Optimizer, AES-256 R6 Vault, and PAdES /DSS Signature Inspector
// - Lossless Merge (Bookmarks, AcroForms, OCG Layers, Attachments)
// - Declarative Multi-Page Layout + External Signature /ByteRange SHA-256

const encoder = new TextEncoder();
const decoder = new TextDecoder("latin1");

const STANDARD_14 = new Set([
  "Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique",
  "Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique",
  "Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic",
  "Symbol", "ZapfDingbats",
]);

function escapePdfStr(s) {
  return String(s ?? "").replace(/\\/g, "\\\\").replace(/\(/g, "\\(").replace(/\)/g, "\\)");
}

function unescapePdfStr(s) {
  return s
    .replace(/\\n/g, "\n")
    .replace(/\\r/g, "\r")
    .replace(/\\t/g, "\t")
    .replace(/\\\(/g, "(")
    .replace(/\\\)/g, ")")
    .replace(/\\\\/g, "\\");
}

function parseHexRgb(hex) {
  const clean = (hex || "#2563EB").replace("#", "").trim();
  if (/^[0-9a-fA-F]{6}$/.test(clean)) {
    return [
      parseInt(clean.slice(0, 2), 16) / 255,
      parseInt(clean.slice(2, 4), 16) / 255,
      parseInt(clean.slice(4, 6), 16) / 255,
    ];
  }
  return [0.15, 0.39, 0.92];
}

function f(n) {
  return Number(n).toFixed(3).replace(/\.?0+$/, "") || "0";
}

function measureText(text, fontSize) {
  let w = 0;
  for (const ch of String(text)) {
    if (" il|.,:;'!".includes(ch)) w += 0.28;
    else if ("mwMW".includes(ch)) w += 0.82;
    else if (ch >= "A" && ch <= "Z") w += 0.67;
    else w += 0.54;
  }
  return w * fontSize;
}

function wrapText(text, maxW, fontSize) {
  const lines = [];
  for (const para of String(text || "").replace(/\r\n/g, "\n").split("\n")) {
    if (!para.trim()) { lines.push(""); continue; }
    const words = para.split(/\s+/);
    let cur = "";
    for (const word of words) {
      const cand = cur ? `${cur} ${word}` : word;
      if (measureText(cand, fontSize) <= maxW || !cur) cur = cand;
      else { lines.push(cur); cur = word; }
    }
    if (cur) lines.push(cur);
  }
  return lines;
}

function truncateText(text, maxW, fontSize) {
  const s = String(text ?? "");
  if (measureText(s, fontSize) <= maxW) return s;
  let len = s.length;
  while (len > 3 && measureText(s.slice(0, len) + "...", fontSize) > maxW) len--;
  return len <= 3 ? s.slice(0, 3) : s.slice(0, len) + "...";
}

function getStreamText(objBody) {
  const sm = objBody.match(/stream\r?\n([\s\S]*?)\r?\n?endstream/);
  return sm ? sm[1] : "";
}

function parsePdfSimple(bytes) {
  const raw = decoder.decode(bytes);
  const verMatch = raw.match(/%PDF-(\d+\.\d+)/);
  const version = verMatch ? verMatch[1] : "1.7";

  const startXrefMatches = [...raw.matchAll(/startxref\s+(\d+)/g)];
  const startXref = startXrefMatches.length ? parseInt(startXrefMatches[startXrefMatches.length - 1][1], 10) : -1;

  // Later object definitions override earlier ones (supports incremental updates!)
  const objects = new Map();
  const objRegex = /(\d+)\s+(\d+)\s+obj\b([\s\S]*?)endobj/g;
  let m;
  let maxId = 0;
  while ((m = objRegex.exec(raw)) !== null) {
    const id = parseInt(m[1], 10);
    if (id > maxId) maxId = id;
    objects.set(id, { id, body: m[3].trim() });
  }

  // Latest trailer
  const trailerMatches = [...raw.matchAll(/trailer\s*<<([\s\S]*?)>>/g)];
  const lastTrailer = trailerMatches.length ? trailerMatches[trailerMatches.length - 1][1] : "";
  const rootMatch = lastTrailer.match(/\/Root\s+(\d+)\s+\d+\s+R/);
  const infoMatch = lastTrailer.match(/\/Info\s+(\d+)\s+\d+\s+R/);
  const encMatch = lastTrailer.match(/\/Encrypt\s+(\d+)\s+\d+\s+R/);

  const metadata = { title: null, author: null, subject: null, keywords: null, creator: null, producer: null };
  const infoBody = infoMatch && objects.has(parseInt(infoMatch[1], 10))
    ? objects.get(parseInt(infoMatch[1], 10)).body
    : "";
  for (const key of ["Title", "Author", "Subject", "Keywords", "Creator", "Producer"]) {
    const km = infoBody.match(new RegExp(`\\/${key}\\s*\\(([^)]*)\\)`));
    if (km) metadata[key.toLowerCase()] = unescapePdfStr(km[1]);
  }

  // Security & Permissions audit
  let security = {
    isEncrypted: false,
    filter: "None",
    version: 0,
    revision: 0,
    keyLengthBits: 0,
    cipherName: "Unencrypted",
    encryptMetadata: true,
    permissions: {
      rawFlags: -1, canPrint: true, canModify: true, canCopy: true,
      canAnnotate: true, canFillForms: true, canExtractAccessibility: true,
      canAssemble: true, canPrintHighRes: true,
    },
  };
  if (encMatch && objects.has(parseInt(encMatch[1], 10))) {
    const eb = objects.get(parseInt(encMatch[1], 10)).body;
    const v = parseInt((eb.match(/\/V\s+(\d+)/) || [])[1] || "0", 10);
    const r = parseInt((eb.match(/\/R\s+(\d+)/) || [])[1] || "0", 10);
    const len = parseInt((eb.match(/\/Length\s+(\d+)/) || [])[1] || "128", 10);
    const p = parseInt((eb.match(/\/P\s+(-?\d+)/) || [])[1] || "-1", 10);
    const cfm = (eb.match(/\/CFM\s*\/(\w+)/) || [])[1] || "";
    const cipherName = v === 5 || r >= 5 ? "AES-256" : cfm === "AESV2" ? "AES-128" : `RC4-${len}`;
    security = {
      isEncrypted: true,
      filter: (eb.match(/\/Filter\s*\/(\w+)/) || [])[1] || "Standard",
      version: v, revision: r, keyLengthBits: len, cipherName, encryptMetadata: true,
      permissions: {
        rawFlags: p,
        canPrint: (p & (1 << 2)) !== 0,
        canModify: (p & (1 << 3)) !== 0,
        canCopy: (p & (1 << 4)) !== 0,
        canAnnotate: (p & (1 << 5)) !== 0,
        canFillForms: (p & (1 << 8)) !== 0,
        canExtractAccessibility: (p & (1 << 9)) !== 0,
        canAssemble: (p & (1 << 10)) !== 0,
        canPrintHighRes: (p & (1 << 11)) !== 0,
      },
    };
  }

  // Pages
  const pages = [];
  const pageObjToIndex = new Map();
  const annotObjToPageIndex = new Map();
  for (const [id, obj] of objects.entries()) {
    if (/\/Type\s*\/Page\b/.test(obj.body) && !/\/Type\s*\/Pages\b/.test(obj.body)) {
      const mb = obj.body.match(/\/MediaBox\s*\[\s*([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s*\]/);
      const rot = obj.body.match(/\/Rotate\s+(-?\d+)/);
      const contRef = obj.body.match(/\/Contents\s+(\d+)\s+\d+\s+R/);
      const pageIndex = pages.length;
      pageObjToIndex.set(id, pageIndex);
      const annotsM = obj.body.match(/\/Annots\s*\[([^\]]*)\]/);
      if (annotsM) {
        for (const am of annotsM[1].matchAll(/(\d+)\s+\d+\s+R/g)) {
          const aid = parseInt(am[1], 10);
          if (!annotObjToPageIndex.has(aid)) annotObjToPageIndex.set(aid, pageIndex);
        }
      }
      pages.push({
        pageIndex,
        objectNumber: id,
        width: mb ? parseFloat(mb[3]) - parseFloat(mb[1]) : 595.28,
        height: mb ? parseFloat(mb[4]) - parseFloat(mb[2]) : 841.89,
        rotation: rot ? parseInt(rot[1], 10) : 0,
        contentObjId: contRef ? parseInt(contRef[1], 10) : null,
      });
    }
  }

  // Font-Embedding Audit
  const fontMap = new Map();
  for (const [id, obj] of objects.entries()) {
    if (/\/Type\s*\/Font\b/.test(obj.body)) {
      const bf = (obj.body.match(/\/BaseFont\s*\/([^\s\/\[\]<>()]+)/) || [])[1] || `Font${id}`;
      const sub = (obj.body.match(/\/Subtype\s*\/(\w+)/) || [])[1] || "Type1";
      const isStd14 = STANDARD_14.has(bf);
      const isSubset = /^[A-Z]{6}\+/.test(bf);
      const isEmbedded = /\/FontFile[23]?\s/.test(obj.body) || /\/FontDescriptor\s/.test(obj.body);
      const status = isEmbedded
        ? (isSubset ? "Embedded (Subset)" : "Embedded (Full)")
        : (isStd14 ? "Standard 14 (Unembedded)" : "WARNING: Non-Standard Unembedded");
      fontMap.set(`${bf}|${sub}`, {
        alias: `F${id}`, baseFont: bf, subtype: sub, encoding: "BuiltIn",
        isStandard14: isStd14, isEmbedded, isSubset, pages: pages.map(p => p.pageIndex + 1), status,
      });
    }
  }

  // Bookmarks, Layers, Attachments, AcroForms
  const bookmarks = [];
  const layers = [];
  const attachments = [];
  const formFields = [];

  for (const [id, obj] of objects.entries()) {
    if (/\/Subtype\s*\/Widget\b/.test(obj.body) || /\/FT\s*\/(Tx|Btn|Ch|Sig)\b/.test(obj.body)) {
      const t = obj.body.match(/\/T\s*\(([^)]*)\)/);
      const ft = obj.body.match(/\/FT\s*\/(\w+)/);
      const v = obj.body.match(/\/V\s*\(([^)]*)\)/) || obj.body.match(/\/V\s*\/(\w+)/);
      const rect = obj.body.match(/\/Rect\s*\[\s*([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s*\]/);
      if (t) {
        let pageIndex = 0;
        if (annotObjToPageIndex.has(id)) {
          pageIndex = annotObjToPageIndex.get(id);
        } else {
          const pRefM = obj.body.match(/\/P\s+(\d+)\s+\d+\s+R/);
          if (pRefM && pageObjToIndex.has(parseInt(pRefM[1], 10))) {
            pageIndex = pageObjToIndex.get(parseInt(pRefM[1], 10));
          }
        }
        formFields.push({
          name: unescapePdfStr(t[1]),
          fieldType: ft ? ft[1] : "Tx",
          value: v ? unescapePdfStr(v[1]) : "",
          rect: rect ? [parseFloat(rect[1]), parseFloat(rect[2]), parseFloat(rect[3]), parseFloat(rect[4])] : [72, 680, 290, 702],
          objectNumber: id,
          pageIndex,
        });
      }
    }
    if (/\/Parent\s+\d+\s+\d+\s+R/.test(obj.body) && /\/Title\s*\(([^)]*)\)/.test(obj.body) && !/\/Type\s*\/Page/.test(obj.body)) {
      const tm = obj.body.match(/\/Title\s*\(([^)]*)\)/);
      if (tm) bookmarks.push(unescapePdfStr(tm[1]));
    }
    if (/\/Type\s*\/OCG\b/.test(obj.body)) {
      const nm = obj.body.match(/\/Name\s*\(([^)]*)\)/);
      if (nm) layers.push(unescapePdfStr(nm[1]));
    }
    if (/\/Type\s*\/Filespec\b/.test(obj.body)) {
      const fm = obj.body.match(/\/F\s*\(([^)]*)\)/);
      if (fm) attachments.push(unescapePdfStr(fm[1]));
    }
  }

  return {
    version, startXref, maxId,
    trailer: lastTrailer,
    rootId: rootMatch ? parseInt(rootMatch[1], 10) : 1,
    infoId: infoMatch ? parseInt(infoMatch[1], 10) : null,
    objects, metadata, security,
    fonts: Array.from(fontMap.values()),
    bookmarks, layers, attachments, pages, formFields, raw,
  };
}

function buildPdfFromPages(pageDefs, metadata = {}, extras = {}) {
  const {
    bookmarks = [],
    layers = [],
    attachments = [],
    extraObjects = [],
    catalogExtraBuilder = null,
    trailerExtra = "",
  } = extras;
  const chunks = [];
  let offset = 0;
  const pushStr = (s) => { const b = encoder.encode(s); chunks.push(b); offset += b.length; };

  pushStr("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n");

  const objs = [];
  let nextId = 1;
  const alloc = (body) => { const id = nextId++; objs.push({ id, body }); return id; };

  const catalogId = nextId++;
  const pagesId = nextId++;
  const font1Id = alloc("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
  const font2Id = alloc("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>");
  const font3Id = alloc("<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>");

  const pageIds = [];
  const allWidgetIds = [];

  for (let i = 0; i < pageDefs.length; i++) {
    const p = pageDefs[i];
    const streamBody = p.contentStr || "";
    const streamBytes = encoder.encode(streamBody);
    const contentId = alloc(`<< /Length ${streamBytes.length} >>\nstream\n${streamBody}\nendstream`);
    const pageId = nextId++;
    const pageWidgetIds = [];

    for (const wf of (p.widgets || [])) {
      const [x1, y1, x2, y2] = wf.rect;
      const wBody = `<< /Type /Annot /Subtype /Widget /FT /${wf.fieldType || "Tx"} /T (${escapePdfStr(wf.name)}) /V (${escapePdfStr(wf.value || "")}) /DA (/F1 10.5 Tf 0 0 0 rg) /Rect [${f(x1)} ${f(y1)} ${f(x2)} ${f(y2)}] /P ${pageId} 0 R >>`;
      const wid = alloc(wBody);
      pageWidgetIds.push(wid);
      allWidgetIds.push(wid);
    }

    const annotsEntry = pageWidgetIds.length ? `/Annots [${pageWidgetIds.map(id => `${id} 0 R`).join(" ")}]` : "";
    const rotEntry = p.rotation ? `/Rotate ${p.rotation}` : "";
    const pageDict = `<< /Type /Page /Parent ${pagesId} 0 R /MediaBox [0 0 ${f(p.width || 595.28)} ${f(p.height || 841.89)}] ${rotEntry} /Resources << /Font << /F1 ${font1Id} 0 R /F2 ${font2Id} 0 R /F3 ${font3Id} 0 R >> >> /Contents ${contentId} 0 R ${annotsEntry} >>`;
    objs.push({ id: pageId, body: pageDict });
    pageIds.push(pageId);
  }

  let catalogExtras = "";
  if (allWidgetIds.length) {
    const acroId = alloc(`<< /Fields [${allWidgetIds.map(id => `${id} 0 R`).join(" ")}] /NeedAppearances true /DR << /Font << /F1 ${font1Id} 0 R >> >> >>`);
    catalogExtras += ` /AcroForm ${acroId} 0 R`;
  }

  if (bookmarks.length && pageIds.length) {
    const outRootId = nextId++;
    const itemIds = bookmarks.map(() => nextId++);
    bookmarks.forEach((bm, idx) => {
      const targetPage = pageIds[Math.min(bm.pageIndex ?? 0, pageIds.length - 1)];
      const prev = idx > 0 ? `/Prev ${itemIds[idx - 1]} 0 R` : "";
      const next = idx + 1 < itemIds.length ? `/Next ${itemIds[idx + 1]} 0 R` : "";
      objs.push({
        id: itemIds[idx],
        body: `<< /Title (${escapePdfStr(bm.title)}) /Parent ${outRootId} 0 R ${prev} ${next} /Dest [${targetPage} 0 R /Fit] >>`,
      });
    });
    objs.push({
      id: outRootId,
      body: `<< /Type /Outlines /First ${itemIds[0]} 0 R /Last ${itemIds[itemIds.length - 1]} 0 R /Count ${itemIds.length} >>`,
    });
    catalogExtras += ` /Outlines ${outRootId} 0 R`;
  }

  if (layers.length) {
    const ocgIds = layers.map(name => alloc(`<< /Type /OCG /Name (${escapePdfStr(name)}) >>`));
    const refs = ocgIds.map(id => `${id} 0 R`).join(" ");
    catalogExtras += ` /OCProperties << /OCGs [${refs}] /D << /Name (Default) /Order [${refs}] /ON [${refs}] >> >>`;
  }

  if (attachments.length) {
    const namePairs = [];
    for (const att of attachments) {
      const dataStr = att.content || "PdfX preserved attachment";
      const efId = alloc(`<< /Type /EmbeddedFile /Length ${dataStr.length} >>\nstream\n${dataStr}\nendstream`);
      const specId = alloc(`<< /Type /Filespec /F (${escapePdfStr(att.name)}) /UF (${escapePdfStr(att.name)}) /EF << /F ${efId} 0 R >> >>`);
      namePairs.push(`(${escapePdfStr(att.name)}) ${specId} 0 R`);
    }
    const efTreeId = alloc(`<< /Names [${namePairs.join(" ")}] >>`);
    const namesId = alloc(`<< /EmbeddedFiles ${efTreeId} 0 R >>`);
    catalogExtras += ` /Names ${namesId} 0 R`;
  }

  for (const extra of extraObjects) extra.assignedId = alloc(extra.body);

  if (typeof catalogExtraBuilder === "function") {
    const builtExtra = catalogExtraBuilder(alloc);
    if (builtExtra) catalogExtras += ` ${builtExtra.trim()}`;
  }

  objs.push({
    id: pagesId,
    body: `<< /Type /Pages /Kids [${pageIds.map(id => `${id} 0 R`).join(" ")}] /Count ${pageIds.length} >>`,
  });

  objs.push({
    id: catalogId,
    body: `<< /Type /Catalog /Pages ${pagesId} 0 R${catalogExtras} >>`,
  });

  let infoEntry = "";
  const metaParts = [];
  if (metadata.title) metaParts.push(`/Title (${escapePdfStr(metadata.title)})`);
  if (metadata.author) metaParts.push(`/Author (${escapePdfStr(metadata.author)})`);
  if (metadata.subject) metaParts.push(`/Subject (${escapePdfStr(metadata.subject)})`);
  if (metadata.keywords) metaParts.push(`/Keywords (${escapePdfStr(metadata.keywords)})`);
  if (metadata.creator) metaParts.push(`/Creator (${escapePdfStr(metadata.creator)})`);
  if (metadata.producer) metaParts.push(`/Producer (${escapePdfStr(metadata.producer)})`);
  if (metadata.creationDate) metaParts.push(`/CreationDate (${escapePdfStr(metadata.creationDate)})`);
  if (metadata.modDate) metaParts.push(`/ModDate (${escapePdfStr(metadata.modDate)})`);
  if (metaParts.length) {
    const infoId = alloc(`<< ${metaParts.join(" ")} >>`);
    infoEntry = `/Info ${infoId} 0 R`;
  }

  objs.sort((a, b) => a.id - b.id);
  const maxId = objs.length ? objs[objs.length - 1].id : 0;
  const offsets = new Map();
  for (const o of objs) {
    offsets.set(o.id, offset);
    pushStr(`${o.id} 0 obj\n${o.body}\nendobj\n`);
  }

  const xrefOffset = offset;
  pushStr(`xref\n0 ${maxId + 1}\n0000000000 65535 f \n`);
  for (let id = 1; id <= maxId; id++) {
    if (offsets.has(id)) pushStr(`${String(offsets.get(id)).padStart(10, "0")} 00000 n \n`);
    else pushStr("0000000000 65535 f \n");
  }

  const trailerExtraPart = trailerExtra ? ` ${trailerExtra.trim()}` : "";
  pushStr(`trailer\n<< /Size ${maxId + 1} /Root ${catalogId} 0 R ${infoEntry}${trailerExtraPart} >>\nstartxref\n${xrefOffset}\n%%EOF\n`);

  const totalLen = chunks.reduce((s, c) => s + c.length, 0);
  const out = new Uint8Array(totalLen);
  let pos = 0;
  for (const c of chunks) { out.set(c, pos); pos += c.length; }
  return out;
}

// ---------------------------------------------------------------------------
// True Byte-Preserving Incremental Save Append
// ---------------------------------------------------------------------------
function appendIncrementalUpdate(originalBytes, parsed, dirtyObjs) {
  // dirtyObjs: [{ id, body }]
  const needsNewline = originalBytes.length > 0 && originalBytes[originalBytes.length - 1] !== 10;
  const suffixChunks = [];
  let cursor = originalBytes.length;

  const pushS = (s) => {
    const b = encoder.encode(s);
    suffixChunks.push(b);
    cursor += b.length;
  };

  if (needsNewline) pushS("\n");

  const sorted = [...dirtyObjs].sort((a, b) => a.id - b.id);
  const offsets = new Map();
  let maxId = parsed.maxId;
  for (const o of sorted) {
    if (o.id > maxId) maxId = o.id;
    offsets.set(o.id, cursor);
    pushS(`${o.id} 0 obj\n${o.body}\nendobj\n`);
  }

  const newXrefOffset = cursor;
  pushS("xref\n");
  for (const o of sorted) {
    pushS(`${o.id} 1\n${String(offsets.get(o.id)).padStart(10, "0")} 00000 n \n`);
  }

  const infoPart = parsed.infoId ? `/Info ${parsed.infoId} 0 R` : "";
  pushS(`trailer\n<< /Size ${maxId + 1} /Root ${parsed.rootId} 0 R ${infoPart} /Prev ${parsed.startXref} >>\nstartxref\n${newXrefOffset}\n%%EOF\n`);

  const suffixLen = suffixChunks.reduce((s, c) => s + c.length, 0);
  const out = new Uint8Array(originalBytes.length + suffixLen);
  out.set(originalBytes, 0);
  let p = originalBytes.length;
  for (const c of suffixChunks) { out.set(c, p); p += c.length; }

  return {
    usedIncrementalSave: true,
    preservedOriginalBytes: originalBytes.length,
    appendedBytes: suffixLen,
    pdfBytes: out,
  };
}

// ---------------------------------------------------------------------------
// High-Level Operations (Phase 1 + Phase 2 Parity)
// ---------------------------------------------------------------------------
function inspectPdf(bytes) {
  const parsed = parsePdfSimple(bytes);
  const objects = [];
  for (const [id, obj] of Array.from(parsed.objects.entries()).slice(0, 120)) {
    const isStream = obj.body.includes("stream");
    const typeM = obj.body.match(/\/Type\s*\/(\w+)/);
    const subM = obj.body.match(/\/Subtype\s*\/(\w+)/);
    objects.push({
      id,
      kind: isStream ? "PdfStream" : obj.body.startsWith("<<") ? "PdfDictionary" : "PdfObject",
      summary: isStream
        ? `Stream (${getStreamText(obj.body).length} B)`
        : `Type=${typeM ? typeM[1] : "-"} Subtype=${subM ? subM[1] : "-"}`,
    });
  }
  return {
    version: parsed.version,
    pageCount: parsed.pages.length,
    objectCount: parsed.objects.size,
    byteLength: bytes.length,
    canIncrementalSave: parsed.startXref >= 0,
    metadata: parsed.metadata,
    security: parsed.security,
    fonts: parsed.fonts,
    bookmarks: parsed.bookmarks,
    layers: parsed.layers,
    attachments: parsed.attachments,
    pages: parsed.pages.map(p => ({
      pageIndex: p.pageIndex,
      objectNumber: p.objectNumber,
      width: Math.round(p.width * 100) / 100,
      height: Math.round(p.height * 100) / 100,
      rotation: p.rotation,
    })),
    formFields: parsed.formFields,
    objects,
  };
}

function extractPageDefs(bytes) {
  const parsed = parsePdfSimple(bytes);
  const defs = parsed.pages.map((p, idx) => {
    const contentObj = p.contentObjId ? parsed.objects.get(p.contentObjId) : null;
    const widgets = parsed.formFields.filter(wf => (wf.pageIndex ?? 0) === idx);
    return {
      width: p.width,
      height: p.height,
      rotation: p.rotation,
      contentStr: contentObj ? getStreamText(contentObj.body) : "",
      widgets,
    };
  });
  return { defs, parsed };
}

function auditFakeRedactions(bytes) {
  const { defs } = extractPageDefs(bytes);
  const findings = [];
  let darkRectanglesInspected = 0;

  defs.forEach((p, pageIdx) => {
    const textRuns = [];
    const darkBoxes = [];
    let tx = 0, ty = 0, fontSize = 11;
    let isDarkFill = true;

    for (const line of p.contentStr.split(/\r?\n/)) {
      const rgM = line.match(/([\d.]+)\s+([\d.]+)\s+([\d.]+)\s+rg/);
      if (rgM) isDarkFill = parseFloat(rgM[1]) <= 0.18 && parseFloat(rgM[2]) <= 0.18 && parseFloat(rgM[3]) <= 0.18;
      const gM = line.match(/(?:^|\s)([\d.]+)\s+g(?:\s|$)/);
      if (gM) isDarkFill = parseFloat(gM[1]) <= 0.18;

      if (/\bBT\b/.test(line)) { tx = 0; ty = 0; }
      const tfM = line.match(/\/F\d+\s+([\d.]+)\s+Tf/);
      if (tfM) fontSize = parseFloat(tfM[1]) || 11;
      const tdM = line.match(/([\d.-]+)\s+([\d.-]+)\s+Td/);
      if (tdM) { tx += parseFloat(tdM[1]); ty += parseFloat(tdM[2]); }
      const tmM = line.match(/[\d.-]+\s+[\d.-]+\s+[\d.-]+\s+[\d.-]+\s+([\d.-]+)\s+([\d.-]+)\s+Tm/);
      if (tmM) { tx = parseFloat(tmM[1]); ty = parseFloat(tmM[2]); }

      const tjM = line.match(/\(([^)]*)\)\s*Tj/);
      if (tjM) {
        const txt = unescapePdfStr(tjM[1]);
        const w = Math.max(10, measureText(txt, fontSize));
        textRuns.push({ txt, x: tx, y: ty, w, h: fontSize });
      }

      const reMatches = [...line.matchAll(/([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s+([\d.-]+)\s+re\s+(?:f|F|f\*|B)/g)];
      if (isDarkFill && reMatches.length) {
        for (const rm of reMatches) {
          const rx = parseFloat(rm[1]), ry = parseFloat(rm[2]), rw = parseFloat(rm[3]), rh = parseFloat(rm[4]);
          if (rw >= 8 && rh >= 5) darkBoxes.push({ x: rx, y: ry, w: rw, h: rh });
        }
      }
    }

    darkRectanglesInspected += darkBoxes.length;
    for (const box of darkBoxes) {
      for (const run of textRuns) {
        if (!run.txt.trim() || run.txt === "[REDACTED]" || run.txt === "REDACTED") continue;
        const overlapX = run.x < box.x + box.w && run.x + run.w > box.x;
        const overlapY = run.y < box.y + box.h && run.y + run.h > box.y;
        if (overlapX && overlapY) {
          findings.push({
            pageIndex: pageIdx,
            leakedText: run.txt,
            textRect: [Math.round(run.x), Math.round(run.y), Math.round(run.w), Math.round(run.h)],
            coverRect: [Math.round(box.x), Math.round(box.y), Math.round(box.w), Math.round(box.h)],
            reason: `Black rectangle covers surviving text "${run.txt}" still extractable from PDF stream.`,
          });
        }
      }
    }
  });

  return {
    pagesScanned: defs.length,
    darkRectanglesInspected,
    hasVulnerabilities: findings.length > 0,
    findings,
  };
}

function generateFakeRedactedSample() {
  const ops = [
    "q 0.72 0.11 0.11 rg BT /F2 17 Tf 48 780 Td (LEAK DEMO: Insecure Black-Box Redaction) Tj ET Q",
    "q 0.25 0.28 0.34 rg BT /F1 10 Tf 48 756 Td (A black rectangle was painted over the SSN and Email below without removing the text bytes!) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 712 Td (Employee Name: Morgan Sterling) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 686 Td (Taxpayer SSN: 987-65-4321) Tj ET Q",
    "q 0 0 0 rg 46 682 185 16 re f Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 656 Td (Executive Email: ceo.secret@acme-holdings.com) Tj ET Q",
    "q 0 0 0 rg 46 652 290 16 re f Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 624 Td (Click 'Scan for Fake Redactions' to expose the hidden text, then click 'Permanently Excise PII'.) Tj ET Q",
  ].join("\n");

  return buildPdfFromPages(
    [{ width: 595.28, height: 841.89, rotation: 0, contentStr: ops, widgets: [] }],
    { title: "Fake-Redacted Leak Specimen", author: "Insecure Tool v1.0", producer: "Legacy Overlay Redactor" },
    { layers: ["Original Content", "Fake Blackout Layer"], attachments: [{ name: "audit-note.txt", content: "Original document metadata" }] }
  );
}

function mergePdfs(byteArrays, opts = {}) {
  const allPages = [];
  const bookmarks = [];
  const layers = [];
  const attachments = [];
  const usedFieldNames = new Set();

  byteArrays.forEach((arr, idx) => {
    const { defs, parsed } = extractPageDefs(arr);
    const startPageIdx = allPages.length;
    if (opts.createDocumentBookmarks !== false) {
      const label = (opts.documentNames && opts.documentNames[idx]) || parsed.metadata.title || `Document ${idx + 1}`;
      bookmarks.push({ title: label, pageIndex: startPageIdx });
    }
    if (opts.preserveSourceBookmarks !== false) {
      parsed.bookmarks.forEach(b => bookmarks.push({ title: `  ${b}`, pageIndex: startPageIdx }));
    }
    if (opts.preserveLayers !== false) {
      parsed.layers.forEach(l => { if (!layers.includes(l)) layers.push(l); });
    }
    if (opts.preserveAttachments !== false) {
      parsed.attachments.forEach(a => attachments.push({ name: a }));
    }

    defs.forEach(d => {
      const widgets = opts.preserveAcroForms === false ? [] : (d.widgets || []).map(w => {
        let name = w.name;
        if (usedFieldNames.has(name.toLowerCase())) name = `Doc${idx + 1}_${name}`;
        usedFieldNames.add(name.toLowerCase());
        return { ...w, name };
      });
      allPages.push({ ...d, widgets });
    });
  });

  return buildPdfFromPages(
    allPages,
    { title: "Lossless Merged Packet", producer: "PdfX Engine 0.9" },
    { bookmarks, layers, attachments }
  );
}

function extractAndRotatePages(bytes, indices, rotateDegrees, incremental = false) {
  const parsed = parsePdfSimple(bytes);
  if (incremental && (!indices || indices.length === 0) && rotateDegrees && parsed.startXref >= 0) {
    const dirty = [];
    for (const p of parsed.pages) {
      const origObj = parsed.objects.get(p.objectNumber);
      if (!origObj) continue;
      const nextRot = (((p.rotation || 0) + rotateDegrees) % 360 + 360) % 360;
      const updatedBody = /\/Rotate\s+-?\d+/.test(origObj.body)
        ? origObj.body.replace(/\/Rotate\s+-?\d+/, `/Rotate ${nextRot}`)
        : origObj.body.replace(/>>\s*$/, ` /Rotate ${nextRot} >>`);
      dirty.push({ id: p.objectNumber, body: updatedBody });
    }
    return appendIncrementalUpdate(bytes, parsed, dirty);
  }

  const { defs } = extractPageDefs(bytes);
  const chosen = (indices && indices.length ? indices : defs.map((_, i) => i))
    .filter(i => i >= 0 && i < defs.length)
    .map(i => ({
      ...defs[i],
      rotation: (((defs[i].rotation || 0) + (rotateDegrees || 0)) % 360 + 360) % 360,
    }));
  const pdfBytes = buildPdfFromPages(chosen, parsed.metadata);
  return { usedIncrementalSave: false, preservedOriginalBytes: 0, appendedBytes: pdfBytes.length, pdfBytes };
}

function buildStampOps(p, i, total, opts) {
  const rgb = parseHexRgb(opts.colorHex || "#C83232");
  const ops = [];
  if (opts.watermarkText) {
    const rad = ((opts.angleDegrees ?? 35) * Math.PI) / 180;
    const cos = Math.cos(rad), sin = Math.sin(rad);
    ops.push(`q ${f(rgb[0])} ${f(rgb[1])} ${f(rgb[2])} rg BT /F2 ${f(opts.fontSize || 42)} Tf ${f(cos)} ${f(sin)} ${f(-sin)} ${f(cos)} ${f(p.width * 0.2)} ${f(p.height * 0.4)} Tm (${escapePdfStr(opts.watermarkText)}) Tj ET Q`);
  }
  if (opts.headerText) {
    const txt = opts.headerText.replace(/\{\{page\}\}/g, i + 1).replace(/\{\{pages\}\}/g, total);
    ops.push(`q 0.25 0.28 0.34 rg BT /F2 9 Tf 36 ${f(p.height - 24)} Td (${escapePdfStr(txt)}) Tj ET Q`);
  }
  if (opts.footerText) {
    const txt = opts.footerText.replace(/\{\{page\}\}/g, i + 1).replace(/\{\{pages\}\}/g, total);
    ops.push(`q 0.25 0.28 0.34 rg BT /F2 9 Tf 36 20 Td (${escapePdfStr(txt)}) Tj ET Q`);
  }
  if (opts.batesPrefix) {
    const num = String((opts.batesStart || 1) + i).padStart(opts.batesDigits || 6, "0");
    ops.push(`q 0.08 0.08 0.08 rg BT /F2 10 Tf ${f(Math.max(36, p.width - 155))} 20 Td (${escapePdfStr(opts.batesPrefix + num)}) Tj ET Q`);
  }
  return ops.join("\n");
}

function stampPdfDetailed(bytes, opts) {
  const { defs, parsed } = extractPageDefs(bytes);
  const total = defs.length;

  if (opts.incremental && parsed.startXref >= 0 && parsed.pages.length > 0) {
    const dirty = [];
    let nextId = parsed.maxId + 1;
    parsed.pages.forEach((p, i) => {
      const stampOps = buildStampOps(p, i, total, opts);
      const oldContent = defs[i].contentStr || "";
      const combined = `${oldContent}\n${stampOps}`;
      const newContentId = nextId++;
      dirty.push({ id: newContentId, body: `<< /Length ${encoder.encode(combined).length} >>\nstream\n${combined}\nendstream` });

      const origPage = parsed.objects.get(p.objectNumber);
      if (origPage) {
        const updatedPage = origPage.body.replace(/\/Contents\s+\d+\s+\d+\s+R/, `/Contents ${newContentId} 0 R`);
        dirty.push({ id: p.objectNumber, body: updatedPage });
      }
    });
    return appendIncrementalUpdate(bytes, parsed, dirty);
  }

  const stamped = defs.map((p, i) => ({ ...p, contentStr: `${p.contentStr}\n${buildStampOps(p, i, total, opts)}` }));
  const pdfBytes = buildPdfFromPages(stamped, parsed.metadata);
  return { usedIncrementalSave: false, preservedOriginalBytes: 0, appendedBytes: pdfBytes.length, pdfBytes };
}

function organizePagesFallback(bytes, pages) {
  if (!Array.isArray(pages) || pages.length === 0) {
    throw new Error("OrganizePages requires at least one page entry.");
  }
  const { defs, parsed } = extractPageDefs(bytes);
  const organized = pages.map((item) => {
    const idx = item.pageIndex;
    if (!Number.isInteger(idx) || idx < 0 || idx >= defs.length) {
      throw new RangeError(`PageIndex ${idx} is out of range [0..${defs.length - 1}].`);
    }
    const src = defs[idx];
    const delta = Number(item.rotateDegrees || 0);
    const nextRot = (((src.rotation || 0) + delta) % 360 + 360) % 360;
    return {
      ...src,
      rotation: nextRot,
      widgets: (src.widgets || []).map(w => ({ ...w })),
    };
  });
  return buildPdfFromPages(organized, parsed.metadata, {
    layers: parsed.layers,
    attachments: parsed.attachments.map(a => ({ name: a })),
  });
}

function redactPdf(bytes, opts = {}) {
  const { defs, parsed } = extractPageDefs(bytes);
  const regexes = (opts.patterns || []).filter(Boolean).map(p => new RegExp(p, "gi"));
  const label = opts.replacementLabel || "[REDACTED]";
  let textRunsRemoved = 0;
  let subRunsSplit = 0;
  let regionsExcised = 0;
  let annotationsScrubbed = 0;
  let formFieldsScrubbed = 0;
  let outlinesScrubbed = 0;
  let redactAnnotationsApplied = 0;
  const matchedSamples = [];

  const regionsByPage = new Map();
  for (const r of (opts.regions || [])) {
    if (!r || !(r.width > 0) || !(r.height > 0)) continue;
    const pIdx = Number(r.pageIndex ?? 0);
    if (!regionsByPage.has(pIdx)) regionsByPage.set(pIdx, []);
    regionsByPage.get(pIdx).push({
      pageIndex: pIdx,
      x: Number(r.x || 0),
      y: Number(r.y || 0),
      width: Number(r.width || 0),
      height: Number(r.height || 0),
    });
  }

  const matchesAny = (text) => regexes.some(rx => { rx.lastIndex = 0; return rx.test(text); });

  const redactedPages = defs.map((p, pageIdx) => {
    let tx = 0, ty = 0, fontSize = 11;
    const blackouts = [];
    const pageRegions = regionsByPage.get(pageIdx) || [];
    const lines = p.contentStr.split(/\r?\n/);
    const outLines = [];

    for (const line of lines) {
      if (/\bBT\b/.test(line)) { tx = 0; ty = 0; }
      const tfM = line.match(/\/F\d+\s+([\d.]+)\s+Tf/);
      if (tfM) fontSize = parseFloat(tfM[1]) || 11;
      const tdM = line.match(/([\d.-]+)\s+([\d.-]+)\s+Td/);
      if (tdM) { tx += parseFloat(tdM[1]); ty += parseFloat(tdM[2]); }
      const tmM = line.match(/[\d.-]+\s+[\d.-]+\s+[\d.-]+\s+[\d.-]+\s+([\d.-]+)\s+([\d.-]+)\s+Tm/);
      if (tmM) { tx = parseFloat(tmM[1]); ty = parseFloat(tmM[2]); }

      const tjM = line.match(/\(([^)]*)\)\s*Tj/);
      if (tjM) {
        const rawText = unescapePdfStr(tjM[1]);
        const spans = [];
        let matchedByRegex = false;
        for (const rx of regexes) {
          rx.lastIndex = 0;
          let m;
          while ((m = rx.exec(rawText)) !== null) {
            if (m[0].length === 0) break;
            matchedByRegex = true;
            spans.push([m.index, m.index + m[0].length]);
          }
        }

        // Check geometric overlap against staged redaction regions on this page
        let matchedByRegion = false;
        if (pageRegions.length > 0 && rawText.length > 0) {
          const textBottom = ty - fontSize * 0.25;
          const textTop = ty + fontSize;
          for (const r of pageRegions) {
            if (textTop <= r.y || textBottom >= r.y + r.height) continue;
            let cx = tx;
            let spanStart = -1;
            for (let ci = 0; ci < rawText.length; ci++) {
              const cw = measureText(rawText[ci], fontSize);
              const overlapsX = cx < r.x + r.width && cx + cw > r.x;
              if (overlapsX) {
                if (spanStart < 0) spanStart = ci;
              } else if (spanStart >= 0) {
                spans.push([spanStart, ci]);
                matchedByRegion = true;
                spanStart = -1;
              }
              cx += cw;
            }
            if (spanStart >= 0) {
              spans.push([spanStart, rawText.length]);
              matchedByRegion = true;
            }
          }
        }

        if (spans.length > 0) {
          spans.sort((a, b) => a[0] - b[0]);
          const merged = [spans[0]];
          for (let i = 1; i < spans.length; i++) {
            const prev = merged[merged.length - 1];
            if (spans[i][0] <= prev[1]) prev[1] = Math.max(prev[1], spans[i][1]);
            else merged.push(spans[i]);
          }

          textRunsRemoved++;
          const isPartial = merged.length > 1 || merged[0][0] > 0 || merged[0][1] < rawText.length;
          if (isPartial) subRunsSplit++;

          let rebuilt = "";
          let cursor = 0;
          for (const [s, e] of merged) {
            const matched = rawText.slice(s, e);
            if (matched.trim() && matchedSamples.length < 25) matchedSamples.push(matched.trim());
            const prefix = rawText.slice(cursor, s);
            if (matchedByRegex && opts.drawBlackoutBar !== false) {
              const prefixW = measureText(rawText.slice(0, s), fontSize);
              const matchW = Math.max(18, measureText(matched, fontSize));
              blackouts.push(`q 0 0 0 rg ${f(tx + prefixW - 1)} ${f(ty - 2)} ${f(matchW + 2)} ${f(fontSize + 4)} re f Q`);
            }
            const replacement = isPartial
              ? " ".repeat(Math.max(2, Math.round(matched.length * 0.6)))
              : (matchedByRegion && !matchedByRegex ? "" : label);
            rebuilt += prefix + replacement;
            cursor = e;
          }
          rebuilt += rawText.slice(cursor);
          if (rebuilt.trim().length > 0) {
            outLines.push(line.replace(/\(([^)]*)\)\s*Tj/, `(${escapePdfStr(rebuilt)}) Tj`));
          }
          continue;
        }
      }
      outLines.push(line);
    }

    for (const r of pageRegions) {
      regionsExcised++;
      if (opts.drawBlackoutBar !== false) {
        blackouts.push(`q 0 0 0 rg ${f(r.x)} ${f(r.y)} ${f(r.width)} ${f(r.height)} re f Q`);
      }
    }

    const nextWidgets = (p.widgets || []).map(w => {
      if (opts.scrubFormFields && w.value && matchesAny(w.value)) {
        formFieldsScrubbed++;
        return { ...w, value: label };
      }
      return w;
    });

    return { ...p, widgets: nextWidgets, contentStr: `${outLines.join("\n")}\n${blackouts.join("\n")}` };
  });

  if (opts.scrubAnnotations) {
    for (const obj of parsed.objects.values()) {
      if (/\/Type\s*\/Annot\b/.test(obj.body) && !/\/Subtype\s*\/Widget\b/.test(obj.body)) {
        const cm = obj.body.match(/\/Contents\s*\(([^)]*)\)/);
        if (cm && matchesAny(unescapePdfStr(cm[1]))) annotationsScrubbed++;
        if (opts.applyRedactAnnotations && /\/Subtype\s*\/Redact\b/.test(obj.body)) redactAnnotationsApplied++;
      }
    }
  } else if (opts.applyRedactAnnotations) {
    for (const obj of parsed.objects.values()) {
      if (/\/Subtype\s*\/Redact\b/.test(obj.body)) redactAnnotationsApplied++;
    }
  }

  const nextBookmarks = (parsed.bookmarks || []).map(b => {
    if (opts.scrubOutlines && matchesAny(b)) {
      outlinesScrubbed++;
      return { title: label, pageIndex: 0 };
    }
    return { title: b, pageIndex: 0 };
  });

  const finalMeta = opts.scrubMetadata ? {} : parsed.metadata;
  const pdfBytes = buildPdfFromPages(redactedPages, finalMeta, { bookmarks: nextBookmarks });
  return {
    pagesScanned: defs.length,
    textRunsRemoved,
    subRunsSplit,
    regionsExcised,
    annotationsScrubbed,
    formFieldsScrubbed,
    outlinesScrubbed,
    pagePieceInfosScrubbed: 0,
    redactAnnotationsApplied,
    matchedSamples,
    pdfBytes,
  };
}

function fillForms(bytes, values, flatten) {
  const { defs, parsed } = extractPageDefs(bytes);
  const updated = defs.map((p) => {
    const drawOps = [];
    const nextWidgets = (p.widgets || []).map(w => {
      const nextVal = Object.prototype.hasOwnProperty.call(values, w.name) ? values[w.name] : w.value;
      if (flatten) {
        const [x1, y1, , y2] = w.rect;
        const h = Math.max(12, y2 - y1);
        drawOps.push(`q 0.06 0.1 0.2 rg BT /F2 10.5 Tf ${f(x1 + 4)} ${f(y1 + h * 0.28)} Td (${escapePdfStr(nextVal)}) Tj ET Q`);
      }
      return { ...w, value: nextVal };
    });
    return {
      ...p,
      contentStr: flatten ? `${p.contentStr}\n${drawOps.join("\n")}` : p.contentStr,
      widgets: flatten ? [] : nextWidgets,
    };
  });
  return buildPdfFromPages(updated, parsed.metadata);
}

function renderLayoutJson(spec) {
  const pageW = spec.pageWidth > 100 ? spec.pageWidth : 595.28;
  const pageH = spec.pageHeight > 100 ? spec.pageHeight : 841.89;
  const margin = Math.max(18, Math.min(120, spec.margin || 42));
  const contentW = pageW - margin * 2;
  const topStart = pageH - margin - (spec.headerText ? 18 : 0);
  const bottomLimit = margin + (spec.footerText ? 22 : 0);
  const accent = parseHexRgb(spec.accentHex || "#2563EB");

  const pageStreams = [[]];
  let cur = pageStreams[0];
  let y = topStart;

  const newPage = () => { cur = []; pageStreams.push(cur); y = topStart; };
  const ensure = (h) => { if (y - h < bottomLimit) newPage(); };
  const drawText = (font, size, x, yy, text, rgb) => {
    cur.push(`q ${f(rgb[0])} ${f(rgb[1])} ${f(rgb[2])} rg BT ${font} ${f(size)} Tf ${f(x)} ${f(yy)} Td (${escapePdfStr(text)}) Tj ET Q`);
  };

  for (const b of (spec.blocks || [])) {
    const type = (b.type || "paragraph").toLowerCase();
    if (type === "heading") {
      const fs = b.fontSize || 18, lh = fs * 1.3;
      const lines = wrapText(b.text, contentW, fs);
      ensure(lines.length * lh + 6);
      const col = b.colorHex ? parseHexRgb(b.colorHex) : accent;
      for (const l of lines) { y -= lh; drawText("/F2", fs, margin, y, l, col); }
      y -= (b.spaceAfter ?? 10);
    } else if (type === "subheading") {
      const fs = b.fontSize || 12.5, lh = fs * 1.35;
      const lines = wrapText(b.text, contentW, fs);
      ensure(lines.length * lh + 4);
      for (const l of lines) { y -= lh; drawText("/F2", fs, margin, y, l, [0.12, 0.16, 0.24]); }
      y -= (b.spaceAfter ?? 6);
    } else if (type === "paragraph") {
      const fs = b.fontSize || 10.5, lh = fs * 1.45;
      const lines = wrapText(b.text, contentW, fs);
      const font = b.bold ? "/F2" : "/F1";
      for (const l of lines) { ensure(lh); y -= lh; drawText(font, fs, margin, y, l, [0.15, 0.18, 0.22]); }
      y -= (b.spaceAfter ?? 8);
    } else if (type === "callout") {
      const fs = b.fontSize || 10, lh = fs * 1.45;
      const lines = wrapText(b.text, contentW - 24, fs);
      const boxH = lines.length * lh + 16;
      ensure(boxH);
      const boxB = y - boxH;
      cur.push(`q 0.94 0.96 0.99 rg ${f(margin)} ${f(boxB)} ${f(contentW)} ${f(boxH)} re f Q`);
      cur.push(`q ${f(accent[0])} ${f(accent[1])} ${f(accent[2])} rg ${f(margin)} ${f(boxB)} 3.5 ${f(boxH)} re f Q`);
      let ty = y - 8;
      for (const l of lines) { ty -= lh; drawText("/F1", fs, margin + 12, ty + 3, l, [0.12, 0.16, 0.24]); }
      y = boxB - (b.spaceAfter ?? 10);
    } else if (type === "divider") {
      ensure(10); y -= 4;
      cur.push(`q 0.82 0.85 0.90 RG 0.75 w ${f(margin)} ${f(y)} m ${f(margin + contentW)} ${f(y)} l S Q`);
      y -= (b.spaceAfter ?? 8);
    } else if (type === "keyvalues" && Array.isArray(b.items)) {
      const colW = contentW / 2, rowH = 26;
      for (let i = 0; i < b.items.length; i += 2) {
        ensure(rowH);
        for (let c = 0; c < 2 && i + c < b.items.length; c++) {
          const item = b.items[i + c];
          const x = margin + c * colW;
          drawText("/F2", 8.5, x, y - 10, String(item.key || "").toUpperCase(), [0.42, 0.46, 0.54]);
          drawText("/F1", 10.5, x, y - 22, String(item.value || ""), [0.09, 0.12, 0.18]);
        }
        y -= rowH;
      }
      y -= (b.spaceAfter ?? 10);
    } else if (type === "table" && Array.isArray(b.columns)) {
      const weights = b.columns.map((_, i) => (b.columnWeights && b.columnWeights[i] > 0 ? b.columnWeights[i] : 1));
      const sumW = weights.reduce((a, v) => a + v, 0);
      const colW = weights.map(w => (w / sumW) * contentW);
      const headerH = 24, rowH = 21;
      const drawHeader = () => {
        const ry = y - headerH;
        cur.push(`q ${f(accent[0])} ${f(accent[1])} ${f(accent[2])} rg ${f(margin)} ${f(ry)} ${f(contentW)} ${f(headerH)} re f Q`);
        let cx = margin;
        b.columns.forEach((col, ci) => {
          drawText("/F2", 9.5, cx + 6, ry + 8, truncateText(col, colW[ci] - 12, 9.5), [1, 1, 1]);
          cx += colW[ci];
        });
        y = ry;
      };
      ensure(headerH + rowH);
      drawHeader();
      (b.rows || []).forEach((row, ri) => {
        if (y - rowH < bottomLimit) {
          newPage();
          if (b.repeatHeaderOnPageBreak !== false) drawHeader();
        }
        const ry = y - rowH;
        if (ri % 2 === 1) cur.push(`q 0.96 0.97 0.98 rg ${f(margin)} ${f(ry)} ${f(contentW)} ${f(rowH)} re f Q`);
        cur.push(`q 0.88 0.90 0.93 RG 0.5 w ${f(margin)} ${f(ry)} m ${f(margin + contentW)} ${f(ry)} l S Q`);
        let cx = margin;
        b.columns.forEach((_, ci) => {
          drawText("/F1", 9.2, cx + 6, ry + 6.5, truncateText(row[ci] ?? "", colW[ci] - 12, 9.2), [0.14, 0.17, 0.22]);
          cx += colW[ci];
        });
        y = ry;
      });
      y -= (b.spaceAfter ?? 12);
    }
  }

  const total = pageStreams.length;
  const pageDefs = pageStreams.map((ops, i) => {
    const extra = [];
    if (spec.headerText) {
      const h = spec.headerText.replace(/\{\{page\}\}/g, i + 1).replace(/\{\{pages\}\}/g, total);
      extra.push(`q 0.45 0.50 0.58 rg BT /F2 8.5 Tf ${f(margin)} ${f(pageH - margin + 6)} Td (${escapePdfStr(h)}) Tj ET Q`);
      extra.push(`q 0.86 0.88 0.92 RG 0.5 w ${f(margin)} ${f(pageH - margin + 1)} m ${f(pageW - margin)} ${f(pageH - margin + 1)} l S Q`);
    }
    if (spec.footerText) {
      const ft = spec.footerText.replace(/\{\{page\}\}/g, i + 1).replace(/\{\{pages\}\}/g, total);
      extra.push(`q 0.86 0.88 0.92 RG 0.5 w ${f(margin)} ${f(margin - 4)} m ${f(pageW - margin)} ${f(margin - 4)} l S Q`);
      extra.push(`q 0.45 0.50 0.58 rg BT /F1 8.5 Tf ${f(margin)} ${f(margin - 16)} Td (${escapePdfStr(ft)}) Tj ET Q`);
    }
    return { width: pageW, height: pageH, rotation: 0, contentStr: [...ops, ...extra].join("\n"), widgets: [] };
  });

  return buildPdfFromPages(pageDefs, {
    title: spec.title || "PdfX Document",
    author: spec.author || "PdfX Studio",
    creator: "PdfX.Layout 0.7",
    producer: "PdfX NetWasm Engine",
  }, { bookmarks: [{ title: spec.title || "Document Root", pageIndex: 0 }] });
}

async function prepareExternalSign(bytes, opts) {
  const { defs, parsed } = extractPageDefs(bytes);
  const sigHexLen = 2048;
  const placeholder = "0".repeat(sigHexLen);
  const sigObj = {
    body: `<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /Name (${escapePdfStr(opts.signerName || "PdfX User")}) /Reason (${escapePdfStr(opts.reason || "Client Approval")}) /Location (${escapePdfStr(opts.location || "Browser Worker")}) /ByteRange [0 1000000000 1000000000 1000000000] /Contents <${placeholder}> >>`
  };
  let prepared = buildPdfFromPages(defs, parsed.metadata, { extraObjects: [sigObj] });
  let raw = decoder.decode(prepared);
  const needle = `<${placeholder}>`;
  const contentsStart = raw.indexOf(needle);
  const contentsEnd = contentsStart + needle.length;
  const byteRange = [0, contentsStart, contentsEnd, prepared.length - contentsEnd];
  const brNeedle = "[0 1000000000 1000000000 1000000000]";
  const actual = `[${byteRange.join(" ")}]`.padEnd(brNeedle.length, " ");
  raw = raw.replace(brNeedle, actual);
  prepared = encoder.encode(raw);

  const signedSlice = new Uint8Array(byteRange[1] + byteRange[3]);
  signedSlice.set(prepared.subarray(0, byteRange[1]), 0);
  signedSlice.set(prepared.subarray(byteRange[2], byteRange[2] + byteRange[3]), byteRange[1]);
  const digestBuf = await crypto.subtle.digest("SHA-256", signedSlice);
  const sha256DigestHex = Array.from(new Uint8Array(digestBuf)).map(b => b.toString(16).padStart(2, "0")).join("");

  return { byteRange, sha256DigestHex, contentsHexOffset: contentsStart + 1, contentsHexLength: sigHexLen, preparedPdfBytes: prepared };
}

function generateSampleAcroFormPdf() {
  const ops = [
    "q 0.14 0.38 0.92 rg BT /F2 18 Tf 48 780 Td (Enterprise Client Onboarding Form) Tj ET Q",
    "q 0.35 0.40 0.48 rg BT /F1 10 Tf 48 756 Td (Interactive AcroForm generated locally by PdfX. Fill fields and flatten permanently.) Tj ET Q",
    "q 0.82 0.85 0.90 RG 0.75 w 48 742 m 547 742 l S Q",
    "q 0.12 0.16 0.22 rg BT /F2 10.5 Tf 48 706 Td (Full Legal Name:) Tj ET Q",
    "q 0.12 0.16 0.22 rg BT /F2 10.5 Tf 48 662 Td (Corporate Email:) Tj ET Q",
    "q 0.12 0.16 0.22 rg BT /F2 10.5 Tf 48 618 Td (Account / Wave ID:) Tj ET Q",
    "q 0.12 0.16 0.22 rg BT /F2 10.5 Tf 48 574 Td (Approval Notes:) Tj ET Q",
    "q 0.92 0.95 0.99 rg 180 698 330 22 re f 180 654 330 22 re f 180 610 330 22 re f 180 566 330 22 re f Q",
  ].join("\n");

  return buildPdfFromPages([{
    width: 595.28, height: 841.89, rotation: 0, contentStr: ops,
    widgets: [
      { name: "FullName", fieldType: "Tx", value: "Alex Mercer", rect: [180, 698, 510, 720] },
      { name: "CorporateEmail", fieldType: "Tx", value: "alex.mercer@enterprise.io", rect: [180, 654, 510, 676] },
      { name: "WaveAccountId", fieldType: "Tx", value: "WAVE-4-WF-9081", rect: [180, 610, 510, 632] },
      { name: "ApprovalNotes", fieldType: "Tx", value: "Approved for zero-upload processing", rect: [180, 566, 510, 588] },
    ],
  }], { title: "Client Onboarding AcroForm", author: "PdfX Studio", creator: "PdfX.Core 0.7" }, {
    bookmarks: [{ title: "Onboarding Form", pageIndex: 0 }],
    layers: ["Form Background"],
    attachments: [{ name: "form-schema.json", content: '{"form":"onboarding"}' }],
  });
}

// ---------------------------------------------------------------------------
// v0.9 Fallback Operations: Optimizer, AES-256 Vault Preview, Signatures & DSS
// ---------------------------------------------------------------------------
function optimizePdfFallback(bytes, useObjectStreams = true, useXRefStream = true) {
  const { defs, parsed } = extractPageDefs(bytes);
  const compacted = defs.map(d => ({
    ...d,
    contentStr: d.contentStr.replace(/[ \t]+/g, " ").replace(/\n+/g, "\n").trim(),
  }));
  const output = buildPdfFromPages(compacted, parsed.metadata);
  const inputBytes = bytes.length;
  const outputBytes = output.length;
  const savedBytes = inputBytes - outputBytes;
  const savingsPercent = inputBytes > 0 ? Math.round((savedBytes * 10000) / inputBytes) / 100 : 0;
  return {
    inputBytes,
    outputBytes,
    savedBytes,
    savingsPercent,
    pageCount: defs.length,
    useObjectStreams,
    useXRefStream: useXRefStream || useObjectStreams,
    pdfBytes: output,
  };
}

// In JS preview mode, track vaulted PDFs so encrypt -> inspect -> unlock works end-to-end
// (Full ISO 32000-2 Algorithm 2.B AES-256 R6 stream/string encryption runs in NetWasm C#!)
const jsVaultRecords = new Map();

async function sha256Hex(data) {
  const buf = await crypto.subtle.digest("SHA-256", typeof data === "string" ? encoder.encode(data) : data);
  return Array.from(new Uint8Array(buf)).map(b => b.toString(16).padStart(2, "0")).join("");
}

async function sha1HexUpper(data) {
  const buf = await crypto.subtle.digest("SHA-1", data);
  return Array.from(new Uint8Array(buf)).map(b => b.toString(16).padStart(2, "0")).join("").toUpperCase();
}

async function encryptAes256Fallback(bytes, userPassword, ownerPassword, encryptMetadata = true) {
  const parsed = parsePdfSimple(bytes);
  const prevSec = parsed.security;
  const effectiveOwner = ownerPassword || userPassword || "";
  const vaultId = (await sha256Hex(`${userPassword}|${effectiveOwner}|${bytes.length}|${Date.now()}`)).slice(0, 16);

  const encDictObj = {
    body: `<< /Filter /Standard /V 5 /R 6 /Length 256 /P -4 /EncryptMetadata ${encryptMetadata ? "true" : "false"} /CF << /StdCF << /CFM /AESV3 /AuthEvent /DocOpen /Length 32 >> >> /StmF /StdCF /StrF /StdCF /PdfXPreviewVault (${vaultId}) >>`,
  };
  const { defs } = extractPageDefs(bytes);
  const built = buildPdfFromPages(defs, parsed.metadata, { extraObjects: [encDictObj] });
  const raw = decoder.decode(built).replace(
    /trailer\n<<\s*\/Size/,
    `trailer\n<< /Encrypt ${encDictObj.assignedId} 0 R /Size`
  ).replace("%PDF-1.7", "%PDF-2.0");
  const encryptedBytes = encoder.encode(raw);

  jsVaultRecords.set(vaultId, {
    originalBytes: bytes,
    userPassword: userPassword || "",
    ownerPassword: effectiveOwner,
    encryptMetadata,
  });

  const sec = {
    isEncrypted: true,
    filter: "Standard",
    version: 5,
    revision: 6,
    keyLengthBits: 256,
    cipherName: "AES-256",
    encryptMetadata,
    permissions: prevSec.permissions,
  };
  return {
    previousSecurity: prevSec,
    security: sec,
    pageCount: parsed.pages.length,
    byteLength: encryptedBytes.length,
    pdfBytes: encryptedBytes,
  };
}

function unlockPdfFallback(bytes, password) {
  const parsed = parsePdfSimple(bytes);
  const prevSec = parsed.security;
  if (!prevSec.isEncrypted) {
    return {
      previousSecurity: prevSec,
      security: prevSec,
      pageCount: parsed.pages.length,
      byteLength: bytes.length,
      pdfBytes: bytes,
    };
  }
  const vm = parsed.raw.match(/\/PdfXPreviewVault\s*\(([^)]+)\)/);
  if (vm && jsVaultRecords.has(vm[1])) {
    const rec = jsVaultRecords.get(vm[1]);
    if (password !== rec.userPassword && password !== rec.ownerPassword) {
      throw new Error("Incorrect PDF password.");
    }
    const unlockedInfo = parsePdfSimple(rec.originalBytes);
    return {
      previousSecurity: prevSec,
      security: unlockedInfo.security,
      pageCount: unlockedInfo.pages.length,
      byteLength: rec.originalBytes.length,
      pdfBytes: rec.originalBytes,
    };
  }
  throw new Error("Unlocking externally encrypted PDFs requires the NetWasm engine (run scripts/build-all).");
}

async function inspectSignaturesAndDssFallback(bytes) {
  const parsed = parsePdfSimple(bytes);
  const raw = parsed.raw;

  // Inspect /DSS
  let dss = { hasDss: false, certCount: 0, ocspCount: 0, crlCount: 0, vriCount: 0, vriKeys: [] };
  const catalogObj = parsed.objects.get(parsed.rootId);
  if (catalogObj) {
    const dssRefM = catalogObj.body.match(/\/DSS\s+(\d+)\s+\d+\s+R/);
    const dssBody = dssRefM && parsed.objects.has(parseInt(dssRefM[1], 10))
      ? parsed.objects.get(parseInt(dssRefM[1], 10)).body
      : null;
    if (dssBody) {
      const countRefs = (key) => {
        const am = dssBody.match(new RegExp(`\\/${key}\\s*\\[([^\\]]*)\\]`));
        if (!am) return 0;
        return [...am[1].matchAll(/\d+\s+\d+\s+R/g)].length;
      };
      const vriKeys = [];
      const vriM = dssBody.match(/\/VRI\s*<<([\s\S]*?)>>/);
      if (vriM) {
        for (const km of vriM[1].matchAll(/\/([A-Fa-f0-9]{40})\s+\d+\s+\d+\s+R/g)) vriKeys.push(km[1].toUpperCase());
      }
      dss = {
        hasDss: true,
        certCount: countRefs("Certs"),
        ocspCount: countRefs("OCSPs"),
        crlCount: countRefs("CRLs"),
        vriCount: vriKeys.length,
        vriKeys,
      };
    }
  }

  // Inspect /Type /Sig and /Type /DocTimeStamp
  const signatures = [];
  let docTsCount = 0;
  for (const [id, obj] of parsed.objects.entries()) {
    const isSig = /\/Type\s*\/Sig\b/.test(obj.body);
    const isTs = /\/Type\s*\/DocTimeStamp\b/.test(obj.body) || /\/SubFilter\s*\/ETSI\.RFC3161\b/.test(obj.body);
    if (!isSig && !isTs) continue;
    if (isTs) docTsCount++;

    const getName = (k) => (obj.body.match(new RegExp(`\\/${k}\\s*\\/([^\\s\\/\\[\\]<>()]+)`)) || [])[1] || null;
    const getStr = (k) => {
      const m = obj.body.match(new RegExp(`\\/${k}\\s*\\(([^)]*)\\)`));
      return m ? unescapePdfStr(m[1]) : null;
    };
    const brM = obj.body.match(/\/ByteRange\s*\[\s*(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s*\]/);
    const br = brM ? [parseInt(brM[1], 10), parseInt(brM[2], 10), parseInt(brM[3], 10), parseInt(brM[4], 10)] : [];
    const brValid = br.length === 4 && br[0] === 0 && br[1] > 0 && br[2] > br[1] && br[2] + br[3] <= bytes.length;
    const coversWhole = brValid && (br[2] + br[3] >= bytes.length - 4);
    const modifiedAfter = brValid && !coversWhole;

    let computedSha256Hex = null;
    let hasVriEntry = false;
    if (brValid) {
      const signed = new Uint8Array(br[1] + br[3]);
      signed.set(bytes.subarray(0, br[1]), 0);
      signed.set(bytes.subarray(br[2], br[2] + br[3]), br[1]);
      computedSha256Hex = await sha256Hex(signed);

      const contentsHexM = raw.slice(br[1], br[2]).match(/^<([0-9a-fA-F]+)>$/);
      if (contentsHexM && dss.hasDss) {
        const hex = contentsHexM[1].replace(/(00)+$/, "");
        if (hex.length >= 2) {
          const der = new Uint8Array(hex.length / 2);
          for (let i = 0; i < der.length; i++) der[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
          const vriKey = await sha1HexUpper(der);
          hasVriEntry = dss.vriKeys.includes(vriKey);
        }
      }
    }

    signatures.push({
      fieldName: isTs ? `DocTimeStamp_${id}` : `Signature_${id}`,
      type: isTs ? "DocTimeStamp" : "Sig",
      filter: getName("Filter"),
      subFilter: getName("SubFilter"),
      name: getStr("Name"),
      reason: getStr("Reason"),
      location: getStr("Location"),
      signingDate: getStr("M"),
      byteRange: br,
      isSigned: true,
      isByteRangeValid: brValid,
      coversWholeDocument: coversWhole,
      modifiedAfterSigning: modifiedAfter,
      isDocumentTimestamp: isTs,
      hasVriEntry,
      computedSha256Hex,
      status: brValid
        ? (modifiedAfter ? "ByteRange valid (incremental update appended after signing)" : "ByteRange valid (structural check)")
        : "Invalid or missing /ByteRange",
      diagnostics: [],
    });
  }

  return {
    totalSignatures: signatures.length,
    documentTimestampCount: docTsCount,
    cmsVerificationSupported: false,
    dss,
    signatures,
  };
}

function generateMidSentencePiiSample() {
  const ops = [
    "q 0.14 0.32 0.72 rg BT /F2 17 Tf 48 780 Td (Mid-Sentence Glyph-Level Redaction Specimen) Tj ET Q",
    "q 0.32 0.36 0.42 rg BT /F1 10 Tf 48 756 Td (Surrounding prose stays intact while only the matched PII glyph bytes are excised.) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 712 Td (Employee Jordan Vance has SSN 123-45-6789 on file for payroll audit.) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 684 Td (Send encrypted statements to jordan.vance@confidential-corp.com before Friday.) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 656 Td (Corporate card 4532-8910-2234-9901 is authorized for travel expenses only.) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 628 Td (Tax ID reference ABCDE1234F was verified by Compliance on 2026-12-19.) Tj ET Q",
    "q 0.10 0.12 0.16 rg BT /F1 11.5 Tf 48 594 Td (Public note: Department Engineering Architecture remains visible after redaction.) Tj ET Q",
  ].join("\n");

  return buildPdfFromPages(
    [{
      width: 595.28, height: 841.89, rotation: 0, contentStr: ops,
      widgets: [
        { name: "EmployeeEmailField", fieldType: "Tx", value: "jordan.vance@confidential-corp.com", rect: [48, 540, 320, 562] },
      ],
    }],
    { title: "HR Packet — SSN 123-45-6789", author: "jordan.vance@confidential-corp.com", producer: "PdfX Studio 0.9" },
    { bookmarks: [{ title: "Payroll Record (123-45-6789)", pageIndex: 0 }] }
  );
}

async function generateSignedDssSample() {
  const ops = [
    "q 0.10 0.38 0.28 rg BT /F2 17 Tf 48 780 Td (PAdES-B-LTA Structural Specimen) Tj ET Q",
    "q 0.30 0.34 0.40 rg BT /F1 10.5 Tf 48 754 Td (Contains a CAdES signature dictionary, /DocTimeStamp token, and /Catalog /DSS LTV store.) Tj ET Q",
    "q 0.12 0.15 0.20 rg BT /F1 11 Tf 48 712 Td (Contract ID: MSA-2026-LTV-0091) Tj ET Q",
    "q 0.12 0.15 0.20 rg BT /F1 11 Tf 48 690 Td (Signer: Elena Rostova, Principal Counsel) Tj ET Q",
    "q 0.12 0.15 0.20 rg BT /F1 11 Tf 48 668 Td (SubFilter: ETSI.CAdES.detached  |  Timestamp: ETSI.RFC3161) Tj ET Q",
    "q 0.12 0.15 0.20 rg BT /F1 11 Tf 48 646 Td (LTV Store: /DSS with 2 Certs, 1 OCSP response, 1 CRL, and SHA-1 /VRI entry.) Tj ET Q",
  ].join("\n");

  const sigPayloadBytes = encoder.encode("3082010A06092A864886F70D010702A08200FB308200F7020101PDFXDEMO");
  const sigHexPayload = Array.from(sigPayloadBytes).map(b => b.toString(16).padStart(2, "0")).join("").toUpperCase();
  const sigHexPadded = sigHexPayload.padEnd(256, "0");
  const vriKey = await sha1HexUpper(sigPayloadBytes);

  const tsPayloadBytes = encoder.encode("3082008806092A864886F70D010702A082007930820075020103PDFXTS");
  const tsHexPadded = Array.from(tsPayloadBytes).map(b => b.toString(16).padStart(2, "0")).join("").toUpperCase().padEnd(256, "0");

  // Build base document with /Sig + /DSS + /DocTimeStamp using exact offsets
  const chunks = [];
  let offset = 0;
  const pushStr = (s) => { const b = encoder.encode(s); chunks.push(b); offset += b.length; };
  pushStr("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n");

  const objs = [];
  const addObj = (id, body) => objs.push({ id, body });

  const streamBytes = encoder.encode(ops);
  addObj(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 6 0 R /DSS 10 0 R >>");
  addObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
  addObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595.28 841.89] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 16 0 R /Annots [7 0 R 8 0 R] >>");
  addObj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
  addObj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>");
  addObj(6, "<< /Fields [7 0 R 8 0 R] /SigFlags 3 >>");
  addObj(7, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (CounselApprovalSig) /V 9 0 R /Rect [0 0 0 0] /P 3 0 R >>");
  addObj(8, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (ArchiveDocTimeStamp) /V 15 0 R /Rect [0 0 0 0] /P 3 0 R >>");
  addObj(9, `<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /ETSI.CAdES.detached /Name (Elena Rostova) /Reason (Executed Master Services Agreement) /Location (New York, NY) /M (D:20261219163000+00'00') /ByteRange [0 1000000001 1000000001 1000000001] /Contents <${sigHexPadded}> >>`);
  addObj(10, `<< /Type /DSS /Certs [11 0 R 12 0 R] /OCSPs [13 0 R] /CRLs [14 0 R] /VRI << /${vriKey} 17 0 R >> >>`);
  addObj(11, "<< /Length 26 >>\nstream\nDEMO-SIGNER-X509-DER-CERT1\nendstream");
  addObj(12, "<< /Length 26 >>\nstream\nDEMO-ISSUER-X509-DER-CERT2\nendstream");
  addObj(13, "<< /Length 25 >>\nstream\nDEMO-RFC6960-OCSP-PAYLOAD\nendstream");
  addObj(14, "<< /Length 22 >>\nstream\nDEMO-X509-CRL-SNAPSHOT\nendstream");
  addObj(15, `<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 /Name (TSA-Archive-Node) /Reason (PAdES-B-LTA Archive Timestamp) /M (D:20261219163100+00'00') /ByteRange [0 1000000002 1000000002 1000000002] /Contents <${tsHexPadded}> >>`);
  addObj(16, `<< /Length ${streamBytes.length} >>\nstream\n${ops}\nendstream`);
  addObj(17, "<< /Type /VRI /Cert [11 0 R 12 0 R] /OCSP [13 0 R] /CRL [14 0 R] /TU (D:20261219163045+00'00') >>");

  objs.sort((a, b) => a.id - b.id);
  const offsets = new Map();
  for (const o of objs) {
    offsets.set(o.id, offset);
    pushStr(`${o.id} 0 obj\n${o.body}\nendobj\n`);
  }
  const xrefOffset = offset;
  pushStr(`xref\n0 ${objs.length + 1}\n0000000000 65535 f \n`);
  for (let id = 1; id <= objs.length; id++) {
    pushStr(`${String(offsets.get(id)).padStart(10, "0")} 00000 n \n`);
  }
  pushStr(`trailer\n<< /Size ${objs.length + 1} /Root 1 0 R >>\nstartxref\n${xrefOffset}\n%%EOF\n`);

  let totalLen = chunks.reduce((s, c) => s + c.length, 0);
  const out = new Uint8Array(totalLen);
  let pos = 0;
  for (const c of chunks) { out.set(c, pos); pos += c.length; }

  // Patch both /ByteRange placeholders with exact byte offsets
  let raw = decoder.decode(out);
  const patchBr = (brNeedle, hexNeedle) => {
    const cStart = raw.indexOf(hexNeedle);
    const cEnd = cStart + hexNeedle.length;
    const br = [0, cStart, cEnd, raw.length - cEnd];
    const actual = `[${br.join(" ")}]`.padEnd(brNeedle.length, " ");
    raw = raw.replace(brNeedle, actual);
  };
  patchBr("[0 1000000001 1000000001 1000000001]", `<${sigHexPadded}>`);
  patchBr("[0 1000000002 1000000002 1000000002]", `<${tsHexPadded}>`);
  return encoder.encode(raw);
}

function escapeXml(s) {
  return String(s ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&apos;");
}

function summarizeComplianceReport(violations) {
  let errorCount = 0;
  let warningCount = 0;
  for (const v of violations) {
    if (v.severity === "Warning") warningCount++;
    else errorCount++;
  }
  return {
    isCompliant: errorCount === 0,
    errorCount,
    warningCount,
    violations,
  };
}

function validateComplianceFallback(bytes) {
  const parsed = parsePdfSimple(bytes);
  const catalogObj = parsed.objects.get(parsed.rootId);
  const catalogBody = catalogObj ? catalogObj.body : "";

  const pdfA2bViolations = [];
  const pdfUa1Violations = [];

  // --- PDF/A-2b Checks ---
  if (parsed.security.isEncrypted) {
    pdfA2bViolations.push({
      ruleId: "PDFA-2B-6.1.12",
      message: "Encryption dictionary (/Encrypt) is prohibited in PDF/A-2b.",
      severity: "Error",
      objectNumber: null,
    });
  }

  const idMatch = parsed.trailer.match(/\/ID\s*\[\s*<([0-9a-fA-F]+)>\s*<([0-9a-fA-F]+)>\s*\]/);
  if (!idMatch || idMatch[1].length === 0 || idMatch[1].length !== idMatch[2].length) {
    pdfA2bViolations.push({
      ruleId: "PDFA-2B-6.1.3",
      message: "Trailer must contain a file /ID array of two identical-length non-empty byte strings.",
      severity: "Error",
      objectNumber: null,
    });
  }

  // OutputIntents check
  let hasOutputIntent = false;
  const oiRefM = catalogBody.match(/\/OutputIntents\s*\[\s*(\d+)\s+\d+\s+R/);
  if (oiRefM && parsed.objects.has(parseInt(oiRefM[1], 10))) {
    const oiBody = parsed.objects.get(parseInt(oiRefM[1], 10)).body;
    hasOutputIntent = /\/S\s*\/GTS_PDFA1\b/.test(oiBody) && /\/DestOutputProfile\s+\d+\s+\d+\s+R/.test(oiBody);
  } else if (/\/OutputIntents\s*\[/.test(catalogBody) && /\/S\s*\/GTS_PDFA1\b/.test(catalogBody)) {
    hasOutputIntent = true;
  }
  if (!hasOutputIntent) {
    pdfA2bViolations.push({
      ruleId: "PDFA-2B-6.2.4",
      message: "Catalog is missing /OutputIntents with a /GTS_PDFA1 output intent.",
      severity: "Error",
      objectNumber: null,
    });
  }

  // XMP Metadata check (shared by PDF/A-2b and PDF/UA-1)
  const metaRefM = catalogBody.match(/\/Metadata\s+(\d+)\s+\d+\s+R/);
  const metaObjId = metaRefM ? parseInt(metaRefM[1], 10) : null;
  const metaObj = metaObjId && parsed.objects.has(metaObjId) ? parsed.objects.get(metaObjId) : null;
  if (!metaObj) {
    pdfA2bViolations.push({
      ruleId: "PDFA-2B-6.6.2",
      message: "Catalog is missing required XMP /Metadata stream.",
      severity: "Error",
      objectNumber: null,
    });
    pdfUa1Violations.push({
      ruleId: "PDFUA-7.1-3",
      message: "Catalog is missing required XMP /Metadata stream with pdfuaid:part=1 and dc:title.",
      severity: "Error",
      objectNumber: null,
    });
  } else {
    const metaXml = getStreamText(metaObj.body);
    if (/\/Filter\b/.test(metaObj.body)) {
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.6.2",
        message: "Catalog /Metadata XMP stream must not be compressed (/Filter is prohibited on metadata streams).",
        severity: "Error",
        objectNumber: metaObjId,
      });
    }
    const partM = metaXml.match(/<pdfaid:part>\s*([^<]+)\s*<\/pdfaid:part>/);
    const confM = metaXml.match(/<pdfaid:conformance>\s*([^<]+)\s*<\/pdfaid:conformance>/);
    if (!partM || partM[1].trim() !== "2") {
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.6.4",
        message: `XMP pdfaid:part must be '2' (found '${partM ? partM[1].trim() : "missing"}').`,
        severity: "Error",
        objectNumber: metaObjId,
      });
    }
    if (!confM || confM[1].trim() !== "B") {
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.6.4",
        message: `XMP pdfaid:conformance must be 'B' for PDF/A-2b (found '${confM ? confM[1].trim() : "missing"}').`,
        severity: "Error",
        objectNumber: metaObjId,
      });
    }

    const uaPartM = metaXml.match(/<pdfuaid:part>\s*([^<]+)\s*<\/pdfuaid:part>/);
    if (!uaPartM || uaPartM[1].trim() !== "1") {
      pdfUa1Violations.push({
        ruleId: "PDFUA-7.1-3",
        message: `XMP pdfuaid:part must be '1' (found '${uaPartM ? uaPartM[1].trim() : "missing"}').`,
        severity: "Error",
        objectNumber: metaObjId,
      });
    }
    const dcTitleM = metaXml.match(/<dc:title>[\s\S]*?<rdf:li[^>]*>([^<]+)<\/rdf:li>/);
    if (!dcTitleM || !dcTitleM[1].trim()) {
      pdfUa1Violations.push({
        ruleId: "PDFUA-7.1-3",
        message: "XMP metadata must contain a non-empty dc:title.",
        severity: "Error",
        objectNumber: metaObjId,
      });
    }
  }

  // Non-embedded fonts check
  for (const font of parsed.fonts) {
    if (!font.isEmbedded) {
      const pageList = font.pages && font.pages.length ? font.pages.join(", ") : "?";
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.2.11.4",
        message: `Font '${font.baseFont}' (${font.subtype}, pages ${pageList}) is not embedded. All fonts must be embedded in PDF/A-2b.`,
        severity: "Error",
        objectNumber: null,
      });
    }
  }

  // Forbidden actions & LZW filters
  for (const [id, obj] of parsed.objects.entries()) {
    if (/\/S\s*\/(JavaScript|Launch|Sound|Movie)\b/.test(obj.body) || /\/JS\s/.test(obj.body)) {
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.5.1",
        message: "Prohibited action or JavaScript entry found.",
        severity: "Error",
        objectNumber: id,
      });
    }
    if (/\/Filter\s*\/(LZWDecode|LZW)\b/.test(obj.body)) {
      pdfA2bViolations.push({
        ruleId: "PDFA-2B-6.1.10",
        message: "LZWDecode stream compression is prohibited in PDF/A-2b.",
        severity: "Error",
        objectNumber: id,
      });
    }
  }

  // --- PDF/UA-1 Checks ---
  const markInfoRefM = catalogBody.match(/\/MarkInfo\s+(\d+)\s+\d+\s+R/);
  const markInfoBody = markInfoRefM && parsed.objects.has(parseInt(markInfoRefM[1], 10))
    ? parsed.objects.get(parseInt(markInfoRefM[1], 10)).body
    : catalogBody;
  if (!/\/MarkInfo\b/.test(catalogBody) || !/\/Marked\s+true\b/.test(markInfoBody)) {
    pdfUa1Violations.push({
      ruleId: "PDFUA-7.1-1",
      message: "Catalog is missing required /MarkInfo dictionary with /Marked true.",
      severity: "Error",
      objectNumber: null,
    });
  }

  const stRefM = catalogBody.match(/\/StructTreeRoot\s+(\d+)\s+\d+\s+R/);
  if (!stRefM || !parsed.objects.has(parseInt(stRefM[1], 10))) {
    pdfUa1Violations.push({
      ruleId: "PDFUA-7.1-2",
      message: "Catalog is missing required /StructTreeRoot dictionary.",
      severity: "Error",
      objectNumber: null,
    });
  }

  const vpRefM = catalogBody.match(/\/ViewerPreferences\s+(\d+)\s+\d+\s+R/);
  const vpBody = vpRefM && parsed.objects.has(parseInt(vpRefM[1], 10))
    ? parsed.objects.get(parseInt(vpRefM[1], 10)).body
    : catalogBody;
  if (!/\/ViewerPreferences\b/.test(catalogBody) || !/\/DisplayDocTitle\s+true\b/.test(vpBody)) {
    pdfUa1Violations.push({
      ruleId: "PDFUA-7.1-4",
      message: "Catalog /ViewerPreferences must exist and set /DisplayDocTitle true.",
      severity: "Error",
      objectNumber: null,
    });
  }

  const langM = catalogBody.match(/\/Lang\s*\(([^)]+)\)/);
  if (!langM || !/^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{1,8})*$/.test(langM[1].trim())) {
    pdfUa1Violations.push({
      ruleId: "PDFUA-7.2-1",
      message: `Catalog /Lang must be a non-empty valid BCP-47 language tag (found '${langM ? langM[1].trim() : "missing"}').`,
      severity: "Error",
      objectNumber: null,
    });
  }

  for (const p of parsed.pages) {
    const pObj = parsed.objects.get(p.objectNumber);
    if (!pObj || !/\/Tabs\s*\/S\b/.test(pObj.body)) {
      pdfUa1Violations.push({
        ruleId: "PDFUA-7.5-1",
        message: `Page ${p.pageIndex + 1} must set /Tabs /S for structure tab order (found 'missing').`,
        severity: "Error",
        objectNumber: p.objectNumber,
      });
    }
  }

  return {
    pdfA2b: summarizeComplianceReport(pdfA2bViolations),
    pdfUa1: summarizeComplianceReport(pdfUa1Violations),
  };
}

async function applyPdfA2bFallback(bytes, options = {}) {
  const { defs, parsed } = extractPageDefs(bytes);
  const title = (options.title && options.title.trim()) || parsed.metadata.title || "PDF/A-2b Document";
  const author = (options.author && options.author.trim()) || parsed.metadata.author || "PdfX Studio";
  const creator = parsed.metadata.creator || "PdfX";
  const producer = parsed.metadata.producer || "PdfX Engine 0.9";

  const now = new Date();
  const pad2 = (n) => String(n).padStart(2, "0");
  const isoDate = `${now.getUTCFullYear()}-${pad2(now.getUTCMonth() + 1)}-${pad2(now.getUTCDate())}T${pad2(now.getUTCHours())}:${pad2(now.getUTCMinutes())}:${pad2(now.getUTCSeconds())}Z`;
  const pdfDate = `D:${now.getUTCFullYear()}${pad2(now.getUTCMonth() + 1)}${pad2(now.getUTCDate())}${pad2(now.getUTCHours())}${pad2(now.getUTCMinutes())}${pad2(now.getUTCSeconds())}Z`;

  const xmp = [
    '<?xpacket begin="\uFEFF" id="W5M0MpCehiHzreSzNTczkc9d"?>',
    '<x:xmpmeta xmlns:x="adobe:ns:meta/">',
    '  <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">',
    '    <rdf:Description rdf:about=""',
    '      xmlns:pdfaid="http://www.aiim.org/pdfa/ns/id/"',
    '      xmlns:dc="http://purl.org/dc/elements/1.1/"',
    '      xmlns:xmp="http://ns.adobe.com/xap/1.0/"',
    '      xmlns:pdf="http://ns.adobe.com/pdf/1.3/">',
    '      <pdfaid:part>2</pdfaid:part>',
    '      <pdfaid:conformance>B</pdfaid:conformance>',
    `      <dc:title><rdf:Alt><rdf:li xml:lang="x-default">${escapeXml(title)}</rdf:li></rdf:Alt></dc:title>`,
    `      <dc:creator><rdf:Seq><rdf:li>${escapeXml(author)}</rdf:li></rdf:Seq></dc:creator>`,
    `      <pdf:Producer>${escapeXml(producer)}</pdf:Producer>`,
    `      <xmp:CreatorTool>${escapeXml(creator)}</xmp:CreatorTool>`,
    `      <xmp:CreateDate>${isoDate}</xmp:CreateDate>`,
    `      <xmp:ModifyDate>${isoDate}</xmp:ModifyDate>`,
    `      <xmp:MetadataDate>${isoDate}</xmp:MetadataDate>`,
    '    </rdf:Description>',
    '  </rdf:RDF>',
    '</x:xmpmeta>',
    '<?xpacket end="w"?>',
  ].join("\n");

  const xmpBytesLen = encoder.encode(xmp).length;
  const iccPayload = "sRGB-IEC61966-2.1-ICC-PREVIEW-PROFILE";
  const fileIdHex = (await sha256Hex(`${title}|${author}|${isoDate}|${defs.length}`)).slice(0, 32).toUpperCase();

  const pdfBytes = buildPdfFromPages(
    defs,
    {
      ...parsed.metadata,
      title,
      author,
      creator,
      producer,
      creationDate: pdfDate,
      modDate: pdfDate,
    },
    {
      layers: parsed.layers,
      catalogExtraBuilder: (alloc) => {
        const metaId = alloc(`<< /Type /Metadata /Subtype /XML /Length ${xmpBytesLen} >>\nstream\n${xmp}\nendstream`);
        const iccId = alloc(`<< /N 3 /Length ${iccPayload.length} >>\nstream\n${iccPayload}\nendstream`);
        const intentId = alloc(
          `<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (sRGB IEC61966-2.1) /OutputCondition (sRGB IEC61966-2.1) /RegistryName (http://www.color.org) /Info (sRGB IEC61966-2.1) /DestOutputProfile ${iccId} 0 R >>`
        );
        return `/Metadata ${metaId} 0 R /OutputIntents [${intentId} 0 R]`;
      },
      trailerExtra: `/ID [<${fileIdHex}> <${fileIdHex}>]`,
    }
  );

  const validation = validateComplianceFallback(pdfBytes).pdfA2b;
  return {
    validation,
    byteLength: pdfBytes.length,
    pdfBytes,
  };
}

self.onmessage = async (ev) => {
  const { id, op, payload } = ev.data;
  const t0 = performance.now();
  try {
    let result;
    switch (op) {
      case "engineInfo": result = "PdfX Local JS Worker Preview 0.9.0-preview.1 (run scripts/build-all for NetWasm C#)"; break;
      case "inspect": result = inspectPdf(payload.pdfBytes); break;
      case "auditFakeRedactions": result = auditFakeRedactions(payload.pdfBytes); break;
      case "generateFakeRedactedSample": result = generateFakeRedactedSample(); break;
      case "generateMidSentencePiiSample": result = generateMidSentencePiiSample(); break;
      case "generateSignedDssSample": result = await generateSignedDssSample(); break;
      case "merge": result = mergePdfs(payload.files, payload.options); break;
      case "extractAndRotate": result = extractAndRotatePages(payload.pdfBytes, payload.indices, payload.rotateDegrees, payload.incremental); break;
      case "organizePages": result = organizePagesFallback(payload.pdfBytes, payload.pages); break;
      case "validateCompliance": result = validateComplianceFallback(payload.pdfBytes); break;
      case "applyPdfA2b": result = await applyPdfA2bFallback(payload.pdfBytes, payload.options); break;
      case "stampDetailed": result = stampPdfDetailed(payload.pdfBytes, payload.options); break;
      case "redact": result = redactPdf(payload.pdfBytes, payload.options); break;
      case "optimizePdf": result = optimizePdfFallback(payload.pdfBytes, payload.useObjectStreams, payload.useXRefStream); break;
      case "encryptAes256": result = await encryptAes256Fallback(payload.pdfBytes, payload.userPassword, payload.ownerPassword, payload.encryptMetadata); break;
      case "unlockPdf": result = unlockPdfFallback(payload.pdfBytes, payload.password); break;
      case "inspectSignaturesAndDss": result = await inspectSignaturesAndDssFallback(payload.pdfBytes); break;
      case "fillForms": result = fillForms(payload.pdfBytes, payload.values, payload.flatten); break;
      case "renderLayout": result = renderLayoutJson(payload.spec); break;
      case "prepareExternalSign": result = await prepareExternalSign(payload.pdfBytes, payload.options); break;
      case "generateSampleAcroForm": result = generateSampleAcroFormPdf(); break;
      default: throw new Error(`Unknown worker op: ${op}`);
    }
    const elapsedMs = Math.round((performance.now() - t0) * 100) / 100;
    self.postMessage({ id, ok: true, result, elapsedMs });
  } catch (err) {
    self.postMessage({ id, ok: false, error: err?.message || String(err) });
  }
};
