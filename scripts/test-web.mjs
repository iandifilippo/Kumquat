// Tests the encoders behind the website's "Try it" ring: node scripts/test-web.mjs
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { inflateRawSync } from "node:zlib";
import vm from "node:vm";

const root = new URL("../docs/", import.meta.url);
vm.runInThisContext(readFileSync(new URL("site/convert.js", root), "utf8"));
const { kindOf, extension, _: k } = globalThis.KumquatConvert;
const text = (b) => Buffer.from(b).toString("latin1");
const view = (b) => new DataView(b.buffer, b.byteOffset, b.byteLength);

function picture(width, height, f) {
  const data = new Uint8ClampedArray(width * height * 4);
  for (let i = 0; i < width * height; i++) data.set(f(i % width, Math.floor(i / width)), i * 4);
  return { width, height, data };
}

function readGif(b) {
  const v = view(b), width = v.getUint16(6, true), height = v.getUint16(8, true), frames = [];
  let at = 13;
  let clear = -1;
  for (;;) {
    const kind = b[at++];
    if (kind === 0x3b) break;
    if (kind === 0x21) {
      if (b[at] === 0xf9) clear = b[at + 5];
      at++;
      while (b[at]) at += b[at] + 1;
      at++;
      continue;
    }
    assert.equal(kind, 0x2c);
    const size = 2 << (b[at + 8] & 7), colors = b.subarray(at + 9, at + 9 + size * 3);
    at += 9 + size * 3;
    const bits = b[at++], data = [];
    while (b[at]) { data.push(...b.subarray(at + 1, at + 1 + b[at])); at += b[at] + 1; }
    at++;
    const out = [], reset = 1 << bits;
    let table, width = bits + 1, acc = 0, n = 0, last = null;
    const start = () => { table = Array.from({ length: reset + 2 }, (_, i) => [i]); width = bits + 1; last = null; };
    start();
    for (const byte of data) {
      acc |= byte << n; n += 8;
      while (n >= width) {
        const code = acc & ((1 << width) - 1);
        acc >>>= width; n -= width;
        if (code === reset) { start(); continue; }
        if (code === reset + 1) { n = -99; break; }
        const entry = code < table.length ? table[code] : [...last, last[0]];
        assert.ok(code <= table.length);
        for (const p of entry) out.push(p);
        if (last && table.length < 4096) { table.push([...last, entry[0]]); if (table.length === 1 << width && width < 12) width++; }
        last = entry;
      }
      if (n < 0) break;
    }
    frames.push(out.map((p) => (p === clear ? null : [...colors.subarray(p * 3, p * 3 + 3)])));
  }
  return { width, height, frames };
}

function readZip(b) {
  const v = view(b), files = {};
  let at = v.getUint32(b.length - 6, true);
  for (let i = v.getUint16(b.length - 12, true); i--; ) {
    assert.equal(v.getUint32(at, true), 0x02014b50);
    const size = v.getUint32(at + 20, true), nameSize = v.getUint16(at + 28, true), local = v.getUint32(at + 42, true);
    const name = Buffer.from(b.subarray(at + 46, at + 46 + nameSize)).toString("utf8");
    const body = b.subarray(local + 30 + nameSize, local + 30 + nameSize + size);
    const data = v.getUint16(at + 10, true) === 8 ? inflateRawSync(body) : Buffer.from(body);
    assert.equal(data.length, v.getUint32(at + 24, true));
    assert.equal(k.crc32(data), v.getUint32(at + 16, true));
    files[name] = data.toString("utf8");
    at += 46 + nameSize;
  }
  return files;
}

const tests = {
  "BMP keeps every pixel, bottom row first"() {
    const b = k.bmp(picture(3, 2, (x, y) => [x * 10, y * 10, 7, 255]));
    assert.equal(text(b.subarray(0, 2)), "BM");
    assert.equal(b.length, 54 + 12 * 2);
    assert.deepEqual([...b.subarray(54 + 3, 54 + 6)], [7, 10, 10]);
  },
  "TIFF lists its tags in order"() {
    const b = k.tiff(picture(5, 4, () => [1, 2, 3, 4])), v = view(b), ifd = v.getUint32(4, true), ids = [];
    for (let i = 0; i < v.getUint16(ifd, true); i++) ids.push(v.getUint16(ifd + 2 + i * 12, true));
    assert.deepEqual(ids, [...ids].sort((x, y) => x - y));
    assert.deepEqual([...b.subarray(8, 12)], [1, 2, 3, 4]);
  },
  "GIF decodes to the same colors"() {
    const colors = [[255, 0, 0], [0, 0, 255], [255, 255, 255], [0, 0, 0]], img = picture(40, 30, (x, y) => [...colors[(x >> 3) + (y >> 3) & 3], x === 0 ? 0 : 255]);
    const g = new k.Gif(40, 30, false);
    g.add(img.data, 0);
    const { frames } = readGif(g.finish());
    assert.equal(frames[0].length, 1200);
    frames[0].forEach((c, i) => {
      if (i % 40 === 0) return assert.equal(c, null);
      c.forEach((v, n) => assert.ok(Math.abs(v - img.data[i * 4 + n]) < 9));
    });
  },
  "GIF survives noise, which fills its dictionary many times"() {
    let s = 1;
    const img = picture(300, 200, () => [0, 0, 0].map(() => (s = (s * 1103515245 + 12345) & 0x7fffffff) >> 16 & 255).concat(255));
    const g = new k.Gif(300, 200, true);
    g.add(img.data, 10); g.add(img.data, 10);
    const { frames } = readGif(g.finish());
    assert.equal(frames.length, 2);
    const error = frames[1].reduce((n, c, i) => n + Math.abs(c[0] - img.data[i * 4]) + Math.abs(c[1] - img.data[i * 4 + 1]), 0) / 120000;
    assert.ok(error < 25, `average error ${error}`);
  },
  "PDF points at its own objects"() {
    const jpeg = readFileSync(new URL("assets/sample.jpg", root)), b = k.pdf([{ width: 1600, height: 1067, data: jpeg }, { width: 1067, height: 1600, data: jpeg }]), s = text(b);
    const xref = Number(/startxref\n(\d+)/.exec(s)[1]);
    assert.equal(s.slice(xref, xref + 4), "xref");
    const rows = s.slice(xref).split("\n").slice(3, 11);
    rows.forEach((r, i) => assert.ok(s.slice(Number(r.slice(0, 10))).startsWith(`${i + 1} 0 obj`)));
    assert.match(s, /MediaBox\[0 0 842\.00 561\.51\]/);
    assert.match(s, /MediaBox\[0 0 561\.51 842\.00\]/);
  },
  "ICO says where each size starts"() {
    const b = k.ico([{ size: 16, data: Uint8Array.of(1, 2) }, { size: 256, data: Uint8Array.of(3) }]), v = view(b);
    assert.deepEqual([b[6], b[22]], [16, 0]);
    assert.equal(b[v.getUint32(22 + 12, true)], 3);
  },
  "WAV clips instead of wrapping around"() {
    const b = k.wav([Float32Array.of(0, 2, -2)], 8000), v = view(b);
    assert.deepEqual([v.getInt16(44, true), v.getInt16(46, true), v.getInt16(48, true)], [0, 32767, -32768]);
  },
  async "ZIP keeps accents, empty files and repeated names"() {
    const e = new TextEncoder(), b = await k.zip([{ name: "ñandú.txt", data: e.encode("hola ".repeat(99)) }, { name: "Ñandú.txt", data: e.encode("dos") }, { name: "empty", data: new Uint8Array() }]);
    assert.deepEqual(readZip(b), { "ñandú.txt": "hola ".repeat(99), "Ñandú 2.txt": "dos", empty: "" });
  },
  "CSV: quotes, line breaks, semicolons and a byte order mark"() {
    assert.deepEqual(k.parseTable('\ufeffa,b\r\n"x, ""y""","1\n2"\r\n\r\n'), [["a", "b"], ['x, "y"', "1\n2"]]);
    assert.deepEqual(k.parseTable("a;b\n1,5;2"), [["a", "b"], ["1,5", "2"]]);
    const rows = [["a", "b"], ['q"', "x\ny"], ["", "1;2"]];
    assert.deepEqual(k.parseTable(k.toCSV(rows, ",")), rows);
    assert.deepEqual(k.parseTable(k.toCSV(rows, "\t"), "\t"), rows);
  },
  "JSON only turns into numbers what comes back the same"() {
    const out = JSON.parse(k.toJSON([["v"], ["12.5"], ["007"], ["1.50"], ["4111111111111111"], ["-3"], [""]]));
    assert.deepEqual(out.map((o) => o.v), [12.5, "007", "1.50", "4111111111111111", -3, ""]);
    assert.deepEqual(k.tableFromJSON('{"items":[{"a":1,"b":{"c":2}},{"d":null}]}'), [["a", "b", "d"], ["1", '{"c":2}', ""], ["", "", ""]]);
  },
  async "Excel gets numbers as numbers and escapes the rest"() {
    const files = readZip(await k.xlsx([["n", "<&>"], ["1.5", "007"]])), sheet = files["xl/worksheets/sheet1.xml"];
    assert.match(sheet, /<c r="A2"><v>1\.5<\/v>/);
    assert.match(sheet, /<c r="B2" t="inlineStr">.*007/);
    assert.match(sheet, /&lt;&amp;&gt;/);
  },
  "Markdown can't bring scripts along"() {
    const html = k.markdown('# <script>\n\n[a](javascript:alert(1)) ![x](" onerror=alert(1)) [ok](https://x.y/a_b_c) `**raw**`\n\n[d](data:text/html,x)');
    assert.doesNotMatch(html, /<script|href="javascript|<img|href="data/);
    assert.match(html, /<a href="https:\/\/x\.y\/a_b_c">ok<\/a> <code>\*\*raw\*\*<\/code>/);
  },
  "Markdown: tags can't be broken from inside other tags"() {
    const attack = ["![![a](http://b.invalid/c)](http://d/onerror=document.title='X'//)", "![q](http://b/[x) ](http://d/onerror=alert(1)//)", "[![a](http://i/1.png)](http://d/onclick=x)", "`![a](b.png)` \u00000\u0000"];
    for (const a of attack) {
      const html = k.markdown(a);
      // Quotes pair up inside every tag, and no attribute but these four exists.
      for (const [tag] of html.matchAll(/<[^>]*>/g)) assert.match(tag, /^<\/?(p|code|a|img)( (href|src|alt)="[^"<>]*")*>$/, `${a} gave ${html}`);
    }
    assert.match(k.markdown("[a](http://x/*a*/) *b*"), /href="http:\/\/x\/\*a\*\/">a<\/a> <em>b<\/em>/);
  },
  "Nothing is dropped between tables"() {
    assert.deepEqual(k.parseTable('"Last, First";age\n"X, Y";3'), [["Last, First", "age"], ["X, Y", "3"]]);
    assert.deepEqual(k.tableFromJSON('{"name":"Ana","age":3,"tags":["x","y"]}'), [["name", "age", "tags"], ["Ana", "3", '["x","y"]']]);
    assert.deepEqual(JSON.parse(k.toJSON([["a", "a", "b"], ["1", "2", "3", "4"]])), [{ a: 1, "a 2": 2, b: 3, column4: 4 }]);
    assert.deepEqual(k.tableFromJSON('[{"id":12345678901234567890,"s":"9: 12345678901234567890"}]')[1], ["12345678901234567890", "9: 12345678901234567890"]);
  },
  "Text from old Excel files and UTF-16"() {
    assert.equal(k.decodeText(Uint8Array.of(0x4a, 0x6f, 0x73, 0xe9)), "José");
    assert.equal(k.decodeText(Uint8Array.of(0xff, 0xfe, 0xe9, 0)), "é");
    assert.equal(k.decodeText(new TextEncoder().encode("José")), "José");
  },
  "Knows an animation from a still"() {
    const still = new k.Gif(1, 1, false), moving = new k.Gif(1, 1, true);
    for (const g of [still, moving]) g.add(Uint8ClampedArray.of(1, 2, 3, 255), 10);
    assert.deepEqual([k.moves(still.finish()), k.moves(moving.finish())], [false, true]);
  },
  "Names and kinds"() {
    assert.deepEqual(["a.JPG", ".env", "x.tar.gz", "noext", "a. b"].map(extension), ["jpg", "", "gz", "", ""]);
    assert.equal(k.rename("my.photo.jpg", " Rotated"), "my.photo Rotated.jpg");
    assert.deepEqual([["a.HEIC"], ["", "video/mp4"], ["b.md"], ["", "application/json"], ["c.exe"]].map((a) => kindOf(...a)), ["image", "video", "markdown", "table", "other"]);
  },
  "Every text of the page has its Spanish version"() {
    const html = readFileSync(new URL("index.html", root), "utf8"), js = readFileSync(new URL("site/kumquat.js", root), "utf8");
    const spanish = js.slice(js.indexOf("var ES = {"), js.indexOf("var UI = {"));
    const missing = [...html.matchAll(/data-i18n="([^"]+)"/g)].map((m) => m[1]).filter((key) => !new RegExp(`\\b${key}:`).test(spanish));
    assert.deepEqual(missing, []);
  },
};

let failed = 0;
for (const [name, test] of Object.entries(tests)) {
  try { await test(); console.log("ok   " + name); }
  catch (e) { failed++; console.log("FAIL " + name + "\n" + e.stack); }
}
process.exit(failed ? 1 : 0);
