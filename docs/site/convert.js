/* Kumquat — converts files inside the browser. No dependencies, no network: bytes in, bytes out.
   The encoders at the top are plain functions, tested by scripts/test-web.mjs. */
(function (root) {
  "use strict";

  var text = new TextEncoder();
  function bytes(size) { var a = new Uint8Array(size); return { a: a, v: new DataView(a.buffer) }; }
  function concat(parts) {
    parts = parts.map(function (p) { return typeof p === "string" ? text.encode(p) : p; });
    var out = new Uint8Array(parts.reduce(function (n, p) { return n + p.length; }, 0)), at = 0;
    parts.forEach(function (p) { out.set(p, at); at += p.length; });
    return out;
  }

  /* ---------- Images. `img` is { width, height, data }, RGBA like canvas gives it. ---------- */

  function bmp(img) {
    var w = img.width, h = img.height, row = (w * 3 + 3) & ~3, b = bytes(54 + row * h), d = img.data;
    b.a[0] = 66; b.a[1] = 77;
    b.v.setUint32(2, b.a.length, true); b.v.setUint32(10, 54, true); b.v.setUint32(14, 40, true);
    b.v.setInt32(18, w, true); b.v.setInt32(22, h, true); b.v.setUint16(26, 1, true); b.v.setUint16(28, 24, true);
    b.v.setUint32(34, row * h, true); b.v.setInt32(38, 2835, true); b.v.setInt32(42, 2835, true);
    for (var y = 0; y < h; y++) {
      var o = 54 + (h - 1 - y) * row, i = y * w * 4;
      for (var x = 0; x < w; x++, i += 4) { b.a[o++] = d[i + 2]; b.a[o++] = d[i + 1]; b.a[o++] = d[i]; }
    }
    return b.a;
  }

  function tiff(img) {
    var w = img.width, h = img.height, size = w * h * 4, tags = 11, ifd = 8 + size;
    var b = bytes(ifd + 2 + tags * 12 + 4 + 8), extra = ifd + 2 + tags * 12 + 4, o = ifd + 2;
    b.a[0] = b.a[1] = 73; b.v.setUint16(2, 42, true); b.v.setUint32(4, ifd, true);
    b.a.set(img.data, 8);
    b.v.setUint16(ifd, tags, true);
    function tag(id, type, count, value) {
      b.v.setUint16(o, id, true); b.v.setUint16(o + 2, type, true); b.v.setUint32(o + 4, count, true);
      if (type === 3 && count === 1) b.v.setUint16(o + 8, value, true); else b.v.setUint32(o + 8, value, true);
      o += 12;
    }
    tag(256, 4, 1, w); tag(257, 4, 1, h); tag(258, 3, 4, extra); tag(259, 3, 1, 1); tag(262, 3, 1, 2); tag(273, 4, 1, 8);
    tag(277, 3, 1, 4); tag(278, 4, 1, h); tag(279, 4, 1, size); tag(284, 3, 1, 1); tag(338, 3, 1, 2);
    for (var i = 0; i < 4; i++) b.v.setUint16(extra + i * 2, 8, true);
    return b.a;
  }

  /** `pngs`: [{ size, data }], each a square PNG of at most 256 pixels. */
  function ico(pngs) {
    var head = bytes(6 + pngs.length * 16), at = head.a.length;
    head.v.setUint16(2, 1, true); head.v.setUint16(4, pngs.length, true);
    pngs.forEach(function (p, i) {
      var o = 6 + i * 16;
      head.a[o] = head.a[o + 1] = p.size & 255;
      head.v.setUint16(o + 4, 1, true); head.v.setUint16(o + 6, 32, true);
      head.v.setUint32(o + 8, p.data.length, true); head.v.setUint32(o + 12, at, true);
      at += p.data.length;
    });
    return concat([head.a].concat(pngs.map(function (p) { return p.data; })));
  }

  /** One page per JPEG: [{ width, height, data }]. The long side of each page is that of an A4 sheet. */
  function pdf(jpegs) {
    var parts = ["%PDF-1.4\n%\u00e2\u00e3\n"], length = text.encode(parts[0]).length, starts = [];
    function add(p) { if (typeof p === "string") p = text.encode(p); parts.push(p); length += p.length; }
    function object(n, body, data) {
      starts[n] = length;
      add(n + " 0 obj\n" + body);
      if (data) { add("\nstream\n"); add(data); add("\nendstream"); }
      add("\nendobj\n");
    }
    object(1, "<</Type/Catalog/Pages 2 0 R>>");
    object(2, "<</Type/Pages/Count " + jpegs.length + "/Kids[" + jpegs.map(function (_, i) { return 3 + i * 3 + " 0 R"; }).join(" ") + "]>>");
    jpegs.forEach(function (j, i) {
      var k = 842 / Math.max(j.width, j.height), w = (j.width * k).toFixed(2), h = (j.height * k).toFixed(2), n = 3 + i * 3;
      var draw = text.encode("q " + w + " 0 0 " + h + " 0 0 cm /I Do Q");
      object(n, "<</Type/Page/Parent 2 0 R/MediaBox[0 0 " + w + " " + h + "]/Resources<</XObject<</I " + (n + 1) + " 0 R>>>>/Contents " + (n + 2) + " 0 R>>");
      object(n + 1, "<</Type/XObject/Subtype/Image/Width " + j.width + "/Height " + j.height + "/ColorSpace/DeviceRGB/BitsPerComponent 8/Filter/DCTDecode/Length " + j.data.length + ">>", j.data);
      object(n + 2, "<</Length " + draw.length + ">>", draw);
    });
    var xref = length, count = 3 + jpegs.length * 3;
    add("xref\n0 " + count + "\n0000000000 65535 f \n");
    for (var i = 1; i < count; i++) add(String(starts[i]).padStart(10, "0") + " 00000 n \n");
    add("trailer\n<</Size " + count + "/Root 1 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
    return concat(parts);
  }

  /* ---------- GIF ---------- */

  /** Up to `max` colors for the opaque pixels, by splitting the busiest boxes of colors in two (median cut). */
  function palette(d, max) {
    var count = new Uint32Array(32768), i;
    var skip = Math.max(1, Math.floor(d.length / 4 / 250000)) * 4;
    for (i = 0; i < d.length; i += skip) if (d[i + 3] > 127) count[(d[i] >> 3) << 10 | (d[i + 1] >> 3) << 5 | d[i + 2] >> 3]++;
    var all = [];
    for (i = 0; i < 32768; i++) if (count[i]) all.push(i);
    if (!all.length) return [[0, 0, 0]];
    function box(list) {
      var lo = [31, 31, 31], hi = [0, 0, 0], n = 0;
      list.forEach(function (c) {
        n += count[c];
        for (var k = 0; k < 3; k++) { var v = c >> (10 - k * 5) & 31; if (v < lo[k]) lo[k] = v; if (v > hi[k]) hi[k] = v; }
      });
      var axis = 0;
      for (var k = 1; k < 3; k++) if (hi[k] - lo[k] > hi[axis] - lo[axis]) axis = k;
      return { list: list, n: n, axis: axis, score: (hi[axis] - lo[axis]) * Math.sqrt(n) };
    }
    var boxes = [box(all)];
    while (boxes.length < max) {
      var best = 0;
      for (i = 1; i < boxes.length; i++) if (boxes[i].score > boxes[best].score) best = i;
      var b = boxes[best];
      if (!b.score) break;
      var shift = 10 - b.axis * 5, sum = 0, cut = 0;
      b.list.sort(function (x, y) { return (x >> shift & 31) - (y >> shift & 31); });
      while (cut < b.list.length - 1 && sum < b.n / 2) sum += count[b.list[cut++]];
      boxes.splice(best, 1, box(b.list.slice(0, cut)), box(b.list.slice(cut)));
    }
    return boxes.map(function (b) {
      var s = [0, 0, 0];
      b.list.forEach(function (c) { for (var k = 0; k < 3; k++) s[k] += (c >> (10 - k * 5) & 31) * count[c]; });
      return s.map(function (v) { return Math.round(v / b.n * 255 / 31); });
    });
  }

  function lzw(pixels, bits) {
    var out = [], block = [], acc = 0, used = 0, clear = 1 << bits, next = clear + 2, width = bits + 1, table = new Map();
    function byte(b) { block.push(b); if (block.length === 255) { out.push(Uint8Array.from([255].concat(block))); block = []; } }
    function emit(code) { acc |= code << used; used += width; while (used >= 8) { byte(acc & 255); acc >>>= 8; used -= 8; } }
    emit(clear);
    var prefix = pixels[0];
    for (var i = 1; i < pixels.length; i++) {
      var p = pixels[i], key = prefix << 8 | p, known = table.get(key);
      if (known !== undefined) { prefix = known; continue; }
      emit(prefix);
      if (next < 4096) {
        table.set(key, next);
        if (next === 1 << width && width < 12) width++;
        next++;
      } else { emit(clear); table = new Map(); next = clear + 2; width = bits + 1; }
      prefix = p;
    }
    emit(prefix); emit(clear + 1);
    if (used) byte(acc & 255);
    if (block.length) out.push(Uint8Array.from([block.length].concat(block)));
    out.push(Uint8Array.of(0));
    return concat(out);
  }

  /** Frames are added one at a time, so a long clip never sits in memory whole. */
  function Gif(width, height, animated) {
    var head = bytes(13);
    head.a.set(text.encode("GIF89a")); head.v.setUint16(6, width, true); head.v.setUint16(8, height, true); head.a[10] = 0x70;
    var parts = [head.a];
    if (animated) parts.push(concat([Uint8Array.of(0x21, 0xff, 11), "NETSCAPE2.0", Uint8Array.of(3, 1, 0, 0, 0)]));
    this.add = function (d, hundredths) {
      var colors = palette(d, 255), clear = colors.length, near = new Int16Array(32768).fill(-1), px = new Uint8Array(width * height);
      var bits = 2; while (1 << bits < colors.length + 1) bits++;
      // Ordered dithering: smooth skies without the crawling dots error diffusion gives in motion.
      var bayer = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];
      for (var i = 0, n = 0; n < px.length; n++, i += 4) {
        if (d[i + 3] < 128) { px[n] = clear; continue; }
        var t = (bayer[(Math.floor(n / width) & 3) << 2 | (n % width) & 3] - 7.5) * 0.7;
        var r = Math.max(0, Math.min(255, d[i] + t)), g = Math.max(0, Math.min(255, d[i + 1] + t)), b = Math.max(0, Math.min(255, d[i + 2] + t));
        var key = r >> 3 << 10 | g >> 3 << 5 | b >> 3, c = near[key];
        if (c < 0) {
          var best = Infinity;
          for (var k = 0; k < colors.length; k++) {
            var p = colors[k], dr = p[0] - r, dg = p[1] - g, db = p[2] - b, dist = dr * dr * 2 + dg * dg * 4 + db * db * 3;
            if (dist < best) { best = dist; c = k; }
          }
          near[key] = c;
        }
        px[n] = c;
      }
      var control = bytes(8), at = bytes(10), table = new Uint8Array(3 << bits);
      control.a.set([0x21, 0xf9, 4, 0x09]); control.v.setUint16(4, hundredths || 0, true); control.a[6] = clear;
      at.a[0] = 0x2c; at.v.setUint16(5, width, true); at.v.setUint16(7, height, true); at.a[9] = 0x80 | bits - 1;
      colors.forEach(function (c, i) { table.set(c, i * 3); });
      parts.push(control.a, at.a, table, Uint8Array.of(bits), lzw(px, bits));
    };
    this.finish = function () { return concat(parts.concat([Uint8Array.of(0x3b)])); };
  }

  /* ---------- Sound ---------- */

  /** `channels`: Float32Arrays from -1 to 1. 16 bits. */
  function wav(channels, rate) {
    var n = channels[0].length, c = channels.length, b = bytes(44 + n * c * 2);
    b.a.set(text.encode("RIFF")); b.v.setUint32(4, b.a.length - 8, true); b.a.set(text.encode("WAVEfmt "), 8);
    b.v.setUint32(16, 16, true); b.v.setUint16(20, 1, true); b.v.setUint16(22, c, true); b.v.setUint32(24, rate, true);
    b.v.setUint32(28, rate * c * 2, true); b.v.setUint16(32, c * 2, true); b.v.setUint16(34, 16, true);
    b.a.set(text.encode("data"), 36); b.v.setUint32(40, n * c * 2, true);
    for (var i = 0, o = 44; i < n; i++) for (var k = 0; k < c; k++, o += 2) {
      var s = Math.max(-1, Math.min(1, channels[k][i]));
      b.v.setInt16(o, Math.round(s * (s < 0 ? 32768 : 32767)), true);
    }
    return b.a;
  }

  /* ---------- ZIP ---------- */

  var crcTable;
  function crc32(d) {
    if (!crcTable) {
      crcTable = new Uint32Array(256);
      for (var n = 0; n < 256; n++) { var c = n; for (var k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ c >>> 1 : c >>> 1; crcTable[n] = c; }
    }
    var crc = -1;
    for (var i = 0; i < d.length; i++) crc = crcTable[(crc ^ d[i]) & 255] ^ crc >>> 8;
    return (crc ^ -1) >>> 0;
  }
  async function deflate(d) {
    if (typeof CompressionStream === "undefined") return null;
    try { return new Uint8Array(await new Response(new Blob([d]).stream().pipeThrough(new CompressionStream("deflate-raw"))).arrayBuffer()); }
    catch (e) { return null; } // Older browsers know CompressionStream but not this format.
  }
  /** `files`: [{ name, data }]. Two with the same name both get in, the second as "name 2". */
  async function zip(files) {
    var parts = [], list = [], at = 0, used = {}, now = new Date();
    var time = now.getHours() << 11 | now.getMinutes() << 5 | now.getSeconds() >> 1;
    var date = now.getFullYear() - 1980 << 9 | now.getMonth() + 1 << 5 | now.getDate();
    for (var f of files) {
      var plain = f.name, n = 2;
      while (used["/" + plain.toLowerCase()]) plain = rename(f.name, " " + n++);
      used["/" + plain.toLowerCase()] = true;
      var name = text.encode(plain), small = await deflate(f.data), packed = small && small.length < f.data.length, body = packed ? small : f.data;
      var h = bytes(30), c = bytes(46), crc = crc32(f.data);
      h.v.setUint32(0, 0x04034b50, true); c.v.setUint32(0, 0x02014b50, true); c.v.setUint16(4, 20, true);
      [[h, 4], [c, 6]].forEach(function (p) {
        var v = p[0].v, o = p[1];
        v.setUint16(o, 20, true); v.setUint16(o + 2, 0x0800, true); v.setUint16(o + 4, packed ? 8 : 0, true);
        v.setUint16(o + 6, time, true); v.setUint16(o + 8, date, true); v.setUint32(o + 10, crc, true);
        v.setUint32(o + 14, body.length, true); v.setUint32(o + 18, f.data.length, true); v.setUint16(o + 22, name.length, true);
      });
      c.v.setUint32(42, at, true);
      parts.push(h.a, name, body); list.push(c.a, name);
      at += 30 + name.length + body.length;
    }
    var size = list.reduce(function (n, p) { return n + p.length; }, 0), end = bytes(22);
    end.v.setUint32(0, 0x06054b50, true); end.v.setUint16(8, files.length, true); end.v.setUint16(10, files.length, true);
    end.v.setUint32(12, size, true); end.v.setUint32(16, at, true);
    return concat(parts.concat(list, [end.a]));
  }

  /* ---------- Tables and text ---------- */

  function escape(s) { return String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;"); }

  function parseTable(s, comma) {
    s = s.replace(/^\ufeff/, "");
    if (!comma) {
      var first = s.replace(/"(?:[^"]|"")*"/g, "").split(/\r?\n/, 1)[0];
      comma = [",", ";", "\t"].reduce(function (a, b) { return first.split(b).length > first.split(a).length ? b : a; });
    }
    var rows = [], row = [], cell = "", quoted = false;
    for (var i = 0; i < s.length; i++) {
      var ch = s[i];
      if (quoted) { if (ch !== '"') cell += ch; else if (s[i + 1] === '"') { cell += '"'; i++; } else quoted = false; }
      else if (ch === '"' && cell === "") quoted = true;
      else if (ch === comma) { row.push(cell); cell = ""; }
      else if (ch === "\n" || ch === "\r") { if (ch === "\r" && s[i + 1] === "\n") i++; row.push(cell); rows.push(row); row = []; cell = ""; }
      else cell += ch;
    }
    if (cell !== "" || row.length) { row.push(cell); rows.push(row); }
    return rows.filter(function (r) { return r.length > 1 || r[0] !== ""; });
  }
  function tableFromJSON(s) {
    // Numbers too long for JavaScript, such as ids, are kept digit by digit as text.
    var v = JSON.parse(s.replace(/^\ufeff/, "").replace(/"(?:\\.|[^"\\])*"|-?\d{16,}(?![\d.eE])/g, function (m) { return m[0] === '"' ? m : '"' + m + '"'; }));
    if (!Array.isArray(v)) {
      var only = v && typeof v === "object" ? Object.values(v) : [];
      v = only.length === 1 && Array.isArray(only[0]) ? only[0] : [v];
    }
    function cell(x) { return x == null ? "" : typeof x === "object" ? JSON.stringify(x) : String(x); }
    if (v.every(Array.isArray)) return v.map(function (r) { return r.map(cell); });
    var keys = [], seen = new Set();
    v.forEach(function (o) { Object.keys(Object(o) === o ? o : { value: o }).forEach(function (k) { if (!seen.has(k)) { seen.add(k); keys.push(k); } }); });
    return [keys].concat(v.map(function (o) { o = Object(o) === o ? o : { value: o }; return keys.map(function (k) { return cell(o[k]); }); }));
  }
  /** Whether `s` stays the same as a number: "007", "1e5" and long card numbers don't, and are kept as text. */
  function isNumber(s) { return /^-?(0|[1-9]\d{0,14})(\.\d+)?$/.test(s) && s.replace(/\D/g, "").length <= 15; }
  function toJSON(rows) {
    var names = [], used = new Set(), width = rows.reduce(function (n, r) { return Math.max(n, r.length); }, 0);
    for (var i = 0; i < width; i++) {
      var plain = rows[0][i] || "column" + (i + 1), name = plain, n = 2;
      while (used.has(name)) name = plain + " " + n++;
      used.add(name); names.push(name);
    }
    return JSON.stringify(rows.slice(1).map(function (r) {
      return Object.fromEntries(names.map(function (k, i) {
        var v = r[i] == null ? "" : r[i];
        return [k, isNumber(v) && String(Number(v)) === v ? Number(v) : v];
      }));
    }), null, 2) + "\n";
  }
  function toCSV(rows, comma) {
    return rows.map(function (r) {
      return r.map(function (c) { return c.indexOf(comma) >= 0 || /["\r\n]/.test(c) ? '"' + c.replace(/"/g, '""') + '"' : c; }).join(comma);
    }).join("\r\n") + "\r\n";
  }
  function page(title, body) {
    return '<!doctype html>\n<html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>' + escape(title) +
      "</title><style>body{font:16px/1.6 system-ui,sans-serif;max-width:760px;margin:40px auto;padding:0 20px;color:#1c1917}table{border-collapse:collapse}th,td{border:1px solid #ddd;padding:6px 10px;text-align:left}pre{background:#f6f3f0;padding:14px;overflow:auto;border-radius:8px}blockquote{border-left:3px solid #ff7a22;margin-left:0;padding-left:16px;color:#57534e}img{max-width:100%}</style></head><body>\n" + body + "\n</body></html>\n";
  }
  function toHTML(rows, title) {
    return page(title, "<table>\n" + rows.map(function (r, i) {
      var t = i ? "td" : "th";
      return "<tr>" + r.map(function (c) { return "<" + t + ">" + escape(c) + "</" + t + ">"; }).join("") + "</tr>";
    }).join("\n") + "\n</table>");
  }
  async function xlsx(rows) {
    function column(i) { var s = ""; for (i++; i; i = Math.floor((i - 1) / 26)) s = String.fromCharCode(65 + (i - 1) % 26) + s; return s; }
    var X = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>\n', NS = "http://schemas.openxmlformats.org/", R = NS + "officeDocument/2006/relationships", P = NS + "package/2006/";
    var sheet = rows.map(function (r, y) {
      return '<row r="' + (y + 1) + '">' + r.map(function (c, x) {
        var at = ' r="' + column(x) + (y + 1) + '"';
        if (c === "") return "";
        if (isNumber(c)) return "<c" + at + "><v>" + c + "</v></c>";
        // Control characters aren't allowed in XML.
        return "<c" + at + ' t="inlineStr"><is><t xml:space="preserve">' + escape(c.replace(/[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]/g, "")) + "</t></is></c>";
      }).join("") + "</row>";
    }).join("");
    var files = {
      "[Content_Types].xml": X + '<Types xmlns="' + P + 'content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>',
      "_rels/.rels": X + '<Relationships xmlns="' + P + 'relationships"><Relationship Id="rId1" Type="' + R + '/officeDocument" Target="xl/workbook.xml"/></Relationships>',
      "xl/workbook.xml": X + '<workbook xmlns="' + NS + 'spreadsheetml/2006/main" xmlns:r="' + R + '"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>',
      "xl/_rels/workbook.xml.rels": X + '<Relationships xmlns="' + P + 'relationships"><Relationship Id="rId1" Type="' + R + '/worksheet" Target="worksheets/sheet1.xml"/></Relationships>',
      "xl/worksheets/sheet1.xml": X + '<worksheet xmlns="' + NS + 'spreadsheetml/2006/main"><sheetData>' + sheet + "</sheetData></worksheet>"
    };
    return zip(Object.keys(files).map(function (n) { return { name: n, data: text.encode(files[n]) }; }));
  }

  /** The everyday part of Markdown. Everything is escaped first, so a file can't bring scripts along. */
  function markdown(s) {
    var out = [], list = null, para = [], lines = s.replace(/^\ufeff/, "").split(/\r?\n/);
    function inline(t) {
      // Finished tags wait outside the text, so nothing after them can reach inside.
      var done = [];
      function keep(tag) { done.push(tag); return "\u0000" + (done.length - 1) + "\u0000"; }
      function restore(s) { return s.replace(/\u0000(\d+)\u0000/g, function (_, i) { return restore(done[i]); }); }
      function bare(s) { return s.replace(/\u0000\d+\u0000/g, ""); }
      t = escape(t.replace(/\u0000/g, "")).replace(/`([^`]+)`/g, function (_, c) { return keep("<code>" + c + "</code>"); });
      function link(u) { return /^(https?:|mailto:|#|\.{0,2}\/|[\w-]+(\.[\w-]+)*(\/|$))/i.test(u); }
      t = t.replace(/!\[([^\]]*)\]\(([^)\s]+)\)/g, function (m, a, u) { return link(u) && u === bare(u) ? keep('<img src="' + u + '" alt="' + bare(a) + '">') : m; })
        .replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, function (m, a, u) { return link(u) && u === bare(u) ? keep('<a href="' + u + '">') + a + keep("</a>") : m; })
        .replace(/\*\*(.+?)\*\*/g, "<strong>$1</strong>").replace(/(^|[^*])\*([^*\s][^*]*?)\*/g, "$1<em>$2</em>").replace(/~~(.+?)~~/g, "<del>$1</del>");
      return restore(t);
    }
    function flush() {
      if (para.length) out.push("<p>" + para.map(inline).join("\n") + "</p>");
      if (list) out.push("</" + list + ">");
      para = []; list = null;
    }
    for (var i = 0; i < lines.length; i++) {
      var l = lines[i], m;
      if (m = /^\s*(```|~~~)/.exec(l)) {
        flush(); var code = [];
        while (++i < lines.length && lines[i].trim().indexOf(m[1]) !== 0) code.push(lines[i]);
        out.push("<pre><code>" + escape(code.join("\n")) + "</code></pre>");
      } else if (!l.trim()) flush();
      else if (m = /^(#{1,6})\s+(.*?)\s*#*$/.exec(l)) { flush(); out.push("<h" + m[1].length + ">" + inline(m[2]) + "</h" + m[1].length + ">"); }
      else if (/^\s*([-*_])(\s*\1){2,}\s*$/.test(l)) { flush(); out.push("<hr>"); }
      else if (/^\s*\|.*\|\s*$/.test(l) && /^\s*\|[\s:|-]+\|\s*$/.test(lines[i + 1] || "")) {
        flush();
        var cells = function (r, t) { return "<tr>" + r.trim().slice(1, -1).split("|").map(function (c) { return "<" + t + ">" + inline(c.trim()) + "</" + t + ">"; }).join("") + "</tr>"; };
        out.push("<table>" + cells(l, "th")); i++;
        while (/^\s*\|.*\|\s*$/.test(lines[i + 1] || "")) out.push(cells(lines[++i], "td"));
        out.push("</table>");
      } else if (m = /^\s*(?:([-*+])|\d+[.)])\s+(.*)$/.exec(l)) {
        var kind = m[1] ? "ul" : "ol";
        if (list !== kind) { flush(); list = kind; out.push("<" + kind + ">"); }
        out.push("<li>" + inline(m[2]) + "</li>");
      } else if (m = /^>\s?(.*)$/.exec(l)) { flush(); out.push("<blockquote>" + inline(m[1]) + "</blockquote>"); }
      else { if (list) flush(); para.push(l); }
    }
    flush();
    return out.join("\n");
  }

  /* ---------- Names ---------- */

  function extension(name) { var m = /[^.].*\.([^.\s]{1,10})$/.exec(name); return m ? m[1].toLowerCase() : ""; }
  function base(name) { var e = extension(name); return e ? name.slice(0, -e.length - 1) : name; }
  function rename(name, suffix, ext) { var e = ext || extension(name); return base(name) + suffix + (e ? "." + e : ""); }

  /* =====================================================================
     From here on it needs a browser
     ===================================================================== */

  /** What a tool adds to the name of a file. The page puts its own language here. */
  var words = { compress: "Compressed", rotate: "Rotated", flip: "Flipped", bw: "B&W", metadata: "Clean", files: "Files" };

  function Problem(code) { this.code = code; }
  var MIME = { jpg: "image/jpeg", png: "image/png", webp: "image/webp", gif: "image/gif", tiff: "image/tiff", bmp: "image/bmp", ico: "image/x-icon", pdf: "application/pdf", wav: "audio/wav", zip: "application/zip", csv: "text/csv", tsv: "text/tab-separated-values", json: "application/json", html: "text/html", txt: "text/plain", xlsx: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" };
  var KIND = { image: "jpg jpeg jfif png webp gif bmp svg avif ico heic heif tif tiff jxl", video: "mp4 m4v mov webm mkv ogv", audio: "mp3 wav m4a aac ogg oga opus flac weba aif aiff caf", table: "csv tsv json", markdown: "md markdown" };

  function kindOf(name, type) {
    var e = extension(name || "");
    for (var k in KIND) if (KIND[k].split(" ").indexOf(e) >= 0) return k;
    type = type || "";
    if (/^image\//.test(type)) return "image";
    if (/^video\//.test(type)) return "video";
    if (/^audio\//.test(type)) return "audio";
    if (/^text\/(csv|tab-separated-values)$|^application\/json$/.test(type)) return "table";
    if (type === "text/markdown") return "markdown";
    return "other";
  }

  /** Text as UTF-8 or UTF-16, or else in the encoding Excel uses on Windows. */
  function decodeText(b) {
    if (b[0] === 0xff && b[1] === 0xfe) return new TextDecoder("utf-16le").decode(b);
    if (b[0] === 0xfe && b[1] === 0xff) return new TextDecoder("utf-16be").decode(b);
    try { return new TextDecoder("utf-8", { fatal: true }).decode(b); }
    catch (e) { return new TextDecoder("windows-1252").decode(b); }
  }
  /** Whether a picture moves: only its first frame gets through a canvas. */
  function moves(b) {
    var head = "";
    for (var i = 0; i < Math.min(b.length, 4096); i++) head += String.fromCharCode(b[i]);
    return /^GIF8[\s\S]*(NETSCAPE2\.0|ANIMEXTS1\.0)|^RIFF....WEBP[\s\S]*ANIM|^\x89PNG[\s\S]*acTL/.test(head);
  }

  function pause() { return new Promise(function (r) { setTimeout(r, 0); }); }
  async function read(file) {
    try { return new Uint8Array(await file.arrayBuffer()); } catch (e) { throw new Problem("read"); } // A folder, or a file that moved.
  }

  async function decode(file) {
    var url = URL.createObjectURL(file);
    try {
      var img = new Image();
      img.src = url;
      await img.decode();
      var w = img.naturalWidth, h = img.naturalHeight;
      // An SVG may have no size of its own.
      if (!w || !h) { w = 1024; h = 1024; }
      return { image: img, width: w, height: h };
    } catch (e) { throw new Problem("decode"); }
    finally { setTimeout(function () { URL.revokeObjectURL(url); }, 10000); }
  }
  function canvasOf(w, h) {
    var c = document.createElement("canvas");
    c.width = Math.max(1, Math.round(w)); c.height = Math.max(1, Math.round(h));
    var x = c.getContext("2d", { willReadFrequently: true });
    if (!x) throw new Problem("big");
    return { c: c, x: x };
  }
  function draw(p, opt) {
    opt = opt || {};
    var k = opt.scale || 1, w = p.width * k, h = p.height * k, turn = opt.rotate;
    var o = turn ? canvasOf(h, w) : canvasOf(w, h);
    if (opt.white) { o.x.fillStyle = "#fff"; o.x.fillRect(0, 0, o.c.width, o.c.height); }
    o.x.imageSmoothingQuality = "high";
    if (turn) { o.x.translate(o.c.width, 0); o.x.rotate(Math.PI / 2); }
    if (opt.flip) { o.x.translate(o.c.width, 0); o.x.scale(-1, 1); }
    o.x.drawImage(p.image, 0, 0, turn ? o.c.height : o.c.width, turn ? o.c.width : o.c.height);
    if (opt.gray) {
      var d = pixels(o);
      for (var i = 0; i < d.data.length; i += 4) d.data[i] = d.data[i + 1] = d.data[i + 2] = d.data[i] * 0.2126 + d.data[i + 1] * 0.7152 + d.data[i + 2] * 0.0722;
      o.x.putImageData(d, 0, 0);
    }
    return o;
  }
  function pixels(o) { try { return o.x.getImageData(0, 0, o.c.width, o.c.height); } catch (e) { throw new Problem("big"); } }
  async function encode(o, ext, quality) {
    var type = MIME[ext], blob = await new Promise(function (r) { o.c.toBlob(r, type, quality); });
    if (!blob) throw new Problem("big"); // The picture is larger than this browser's canvas.
    if (blob.type !== type) throw new Problem("encode"); // Safari gives a PNG when it can't write WebP.
    return new Uint8Array(await blob.arrayBuffer());
  }

  async function image(file, id) {
    var p = await decode(file), name = file.name, ext = extension(name), q = 0.9;
    var same = ext === "png" || ext === "webp" ? ext : /^(jpe?g|jfif|heic|heif|tiff?)$/.test(ext) ? "jpg" : "png";
    async function keep(opt, suffix, quality) {
      opt.white = same === "jpg";
      var o = draw(p, opt), out = same, data;
      try { data = await encode(o, same, quality || q); }
      catch (e) { if (e.code !== "encode") throw e; out = "png"; data = await encode(o, "png"); }
      return { name: rename(name, " " + suffix, out), ext: out, data: data };
    }
    switch (id) {
      case "jpg": return { name: rename(name, "", "jpg"), ext: "jpg", data: await encode(draw(p, { white: true }), "jpg", q) };
      case "png": return { name: rename(name, "", "png"), ext: "png", data: await encode(draw(p), "png") };
      case "webp": return { name: rename(name, "", "webp"), ext: "webp", data: await encode(draw(p), "webp", q) };
      case "bmp": return { name: rename(name, "", "bmp"), ext: "bmp", data: bmp(pixels(draw(p, { white: true }))) };
      case "tiff": return { name: rename(name, "", "tiff"), ext: "tiff", data: tiff(pixels(draw(p))) };
      case "gif":
        var o = draw(p, { scale: Math.min(1, 1600 / Math.max(p.width, p.height)) }), g = new Gif(o.c.width, o.c.height, false);
        g.add(pixels(o).data, 0);
        return { name: rename(name, "", "gif"), ext: "gif", data: g.finish() };
      case "ico":
        var icons = [];
        for (var size of [16, 32, 48, 64, 128, 256]) {
          var s = canvasOf(size, size), k = size / Math.max(p.width, p.height), w = p.width * k, h = p.height * k;
          s.x.imageSmoothingQuality = "high";
          s.x.drawImage(p.image, (size - w) / 2, (size - h) / 2, w, h);
          icons.push({ size: size, data: await encode(s, "png") });
        }
        return { name: rename(name, "", "ico"), ext: "ico", data: ico(icons) };
      case "compress":
        // A PNG only gets smaller here by becoming a WebP, which keeps its transparency.
        if (same === "png") {
          try {
            var light = await encode(draw(p), "webp", 0.7);
            if (light.length >= file.size) throw new Problem("small");
            return { name: rename(name, " " + words.compress, "webp"), ext: "webp", data: light };
          } catch (e) { if (e.code !== "encode") throw e; }
        }
        var small = await keep({}, words.compress, 0.6);
        if (small.data.length >= file.size) throw new Problem("small");
        return small;
      case "resize": return keep({ scale: 0.5 }, "50%");
      case "rotate": return keep({ rotate: true }, words.rotate);
      case "flip": return keep({ flip: true }, words.flip);
      case "bw": return keep({ gray: true }, words.bw);
      case "metadata": return keep({}, words.metadata, 0.95);
    }
  }

  async function imagesToPDF(files, progress, stopped) {
    var pages = [];
    for (var f of files) {
      if (stopped()) throw new Problem("stopped");
      var o = draw(await decode(f), { white: true });
      pages.push({ width: o.c.width, height: o.c.height, data: await encode(o, "jpg", 0.9) });
      progress(pages.length / files.length);
    }
    return { name: rename(files[0].name, "", "pdf"), ext: "pdf", data: pdf(pages) };
  }

  var GIF_SECONDS = 15;
  async function video(file, id, progress, stopped) {
    var v = document.createElement("video"), url = URL.createObjectURL(file);
    v.muted = true; v.playsInline = true; v.preload = "auto";
    function when(name, start) {
      return new Promise(function (resolve, reject) {
        var timer = setTimeout(function () { done(reject); }, 20000);
        function ok() { done(resolve); }
        function bad() { done(reject); }
        function done(f) { clearTimeout(timer); v.removeEventListener(name, ok); v.removeEventListener("error", bad); f(new Problem("decode")); }
        v.addEventListener(name, ok); v.addEventListener("error", bad);
        start();
      });
    }
    try {
      await when("loadeddata", function () {
        v.src = url; v.load();
        // iPhones load nothing but the size until a video plays.
        var playing = v.play(); if (playing) playing.catch(function () {});
      });
      v.pause();
      if (!v.videoWidth) throw new Problem("decode");
      if (id === "still") {
        if (v.duration > 0.2 && isFinite(v.duration)) await when("seeked", function () { v.currentTime = Math.min(1, v.duration / 2); });
        return { name: rename(file.name, "", "png"), ext: "png", data: await encode(draw({ image: v, width: v.videoWidth, height: v.videoHeight }), "png") };
      }
      var length = Math.min(GIF_SECONDS, isFinite(v.duration) ? v.duration : GIF_SECONDS), fps = 10, count = Math.max(1, Math.floor(length * fps));
      var o = canvasOf(1, 1), k = Math.min(1, 480 / Math.max(v.videoWidth, v.videoHeight));
      o.c.width = Math.max(1, Math.round(v.videoWidth * k)); o.c.height = Math.max(1, Math.round(v.videoHeight * k));
      var g = new Gif(o.c.width, o.c.height, true);
      for (var i = 0; i < count; i++) {
        if (stopped()) throw new Problem("stopped");
        var at = i / fps;
        if (Math.abs(v.currentTime - at) > 0.001) await when("seeked", function () { v.currentTime = at; });
        if (i && at - v.currentTime > 1.5 / fps) break; // Past the end of a recording that doesn't know its length.
        o.x.drawImage(v, 0, 0, o.c.width, o.c.height);
        g.add(pixels(o).data, 100 / fps);
        progress((i + 1) / count);
        await pause();
      }
      return { name: rename(file.name, "", "gif"), ext: "gif", data: g.finish(), note: v.duration > GIF_SECONDS + 0.5 ? "first" : null };
    } finally { v.removeAttribute("src"); v.load(); URL.revokeObjectURL(url); }
  }

  async function sound(file) {
    var Context = root.OfflineAudioContext || root.webkitOfflineAudioContext, data = await read(file), a;
    if (!Context) throw new Problem("decode");
    try { a = await new Context(2, 44100, 44100).decodeAudioData(data.buffer); } catch (e) { throw new Problem("sound"); }
    if (a.numberOfChannels > 2) { // Surround: mix every channel into two instead of dropping some.
      var mix = new Context(2, a.length, a.sampleRate), source = mix.createBufferSource();
      source.buffer = a; source.connect(mix.destination); source.start();
      a = await mix.startRendering();
    }
    var channels = [];
    for (var i = 0; i < Math.min(2, a.numberOfChannels); i++) channels.push(a.getChannelData(i));
    return { name: rename(file.name, "", "wav"), ext: "wav", data: wav(channels, a.sampleRate) };
  }

  async function table(file, id) {
    var s = decodeText(await read(file)), ext = extension(file.name), rows;
    try { rows = ext === "json" || (!ext && /json/.test(file.type)) ? tableFromJSON(s) : parseTable(s, ext === "tsv" ? "\t" : null); }
    catch (e) { throw new Problem("decode"); }
    if (!rows.length) throw new Problem("decode");
    var data = id === "xlsx" ? await xlsx(rows) : id === "json" ? toJSON(rows) : id === "html" ? toHTML(rows, base(file.name)) : toCSV(rows, id === "tsv" ? "\t" : ",");
    return { name: rename(file.name, "", id), ext: id, data: typeof data === "string" ? text.encode(data) : data };
  }

  /** Runs one slice of the ring on `files`, until `stopped` says true. Gives [{ name, ext, blob, from, note }] and calls `progress` with 0…1. */
  async function run(id, files, progress, stopped) {
    stopped = stopped || function () { return false; };
    progress = progress || function () {};
    var out = [], total = files.reduce(function (n, f) { return n + f.size; }, 0);
    function push(r, from) { out.push({ name: r.name, ext: r.ext, blob: new Blob([r.data], { type: MIME[r.ext] }), from: from, note: r.note }); }
    if (id === "zip") {
      if (total > 1.5e9) throw new Problem("big");
      var list = [];
      for (var f of files) { if (stopped()) throw new Problem("stopped"); list.push({ name: f.name, data: await read(f) }); }
      push({ name: files.length > 1 ? words.files + ".zip" : rename(files[0].name, "", "zip"), ext: "zip", data: await zip(list) }, total);
      return out;
    }
    if (id === "pdf") { push(await imagesToPDF(files, progress, stopped), total); return out; }
    var failed = null;
    for (var i = 0; i < files.length; i++) {
      if (stopped()) throw new Problem("stopped");
      var file = files[i], kind = kindOf(file.name, file.type), done = function (p) { progress((i + p) / files.length); };
      try {
        var r = id === "wav" ? await sound(file)
          : kind === "image" ? await image(file, id)
          : kind === "video" ? await video(file, id, done, stopped)
          : kind === "table" ? await table(file, id)
          : { name: rename(file.name, "", "html"), ext: "html", data: text.encode(page(base(file.name), markdown(decodeText(await read(file))))) };
        if (kind === "image" && moves(await read(file))) r.note = "still";
        push(r, file.size);
      } catch (e) { failed = failed || (e instanceof Problem ? e : new Problem("other")); }
      done(1);
      await pause();
    }
    // One bad file doesn't stop the others.
    if (!out.length) throw failed;
    out.failed = files.length - out.length;
    return out;
  }

  var api = { run: run, words: words, kindOf: kindOf, extension: extension, GIF_SECONDS: GIF_SECONDS, _: { bmp: bmp, tiff: tiff, ico: ico, pdf: pdf, Gif: Gif, wav: wav, zip: zip, crc32: crc32, parseTable: parseTable, tableFromJSON: tableFromJSON, toJSON: toJSON, toCSV: toCSV, toHTML: toHTML, xlsx: xlsx, markdown: markdown, decodeText: decodeText, moves: moves, rename: rename } };
  root.KumquatConvert = api;
})(typeof window === "undefined" ? globalThis : window);
