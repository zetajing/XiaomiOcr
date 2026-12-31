const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const { parseHTML } = require("linkedom");
const { window, document } = parseHTML(
  '<html><body><main id="result"></main><aside id="notice"></aside></body></html>',
);
Object.defineProperty(document, "compatMode", { value: "CSS1Compat" });
global.document = document;
const katex = require("../Assets/katex/katex.min.js");
const marked = require("../Assets/katex/marked.umd.js");
vm.runInNewContext(fs.readFileSync("Assets/katex/preview.js", "utf8"), {
  window,
  document,
  marked,
  katex,
});
const result = document.getElementById("result");
function show(text, formulaOnly = false) {
  return window.showDocument(text, formulaOnly);
}

let stats = show(
  "# 标题\n\n正文 **加粗**、*斜体*与 \\(x_1\\)。\n\n> 引用\n\n1. 第一项\n2. 第二项\n\n- 子项\n  - 嵌套\n\n```text\n$原样代码$\n```\n\n\\[\\frac{x}{y}\\]",
);
assert.equal(stats.errors, 0);
assert.equal(result.querySelector("h1").textContent, "标题");
assert.equal(result.querySelector("strong").textContent, "加粗");
assert.ok(result.querySelector("em"));
assert.ok(result.querySelector("blockquote"));
assert.equal(result.querySelectorAll("ol > li").length, 2);
assert.ok(result.querySelector("ul ul"));
assert.equal(result.querySelector("pre code").textContent, "$原样代码$");
assert.equal(stats.formulas, 2);
assert.equal(result.querySelectorAll(".katex").length, 2);

const table =
  "<fcel>合并 **标题**<lcel><fcel>第三列<nl>\n<ucel><xcel><fcel>值 \\(x^2\\)<nl>";
stats = show("前文\n\n" + table + "\n\n## 后文");
assert.equal(stats.errors, 0);
assert.equal(stats.tables, 1);
const merged = result.querySelector("td");
assert.equal(merged.colSpan, 2);
assert.equal(merged.rowSpan, 2);
assert.equal(result.querySelectorAll("td").length, 3);
assert.ok(result.querySelector("td strong"));
assert.equal(result.querySelectorAll(".katex").length, 1);
assert.equal(result.querySelector("h2").textContent, "后文");
assert.ok(result.textContent.startsWith("前文"));
assert.equal(show("```otsl\n<fcel>A<ecel><nl>\n```").tables, 1);
assert.equal(result.querySelectorAll("td").length, 2);
assert.equal(show("<table><fcel>A<nl></table>").tables, 1);
assert.equal(show("| 名称 | 数值 |\n| --- | --- |\n| A | $x$ |").formulas, 1);
assert.equal(result.querySelectorAll("th").length, 2);

for (const invalid of [
  "<lcel><nl>",
  "<fcel>A<lcel><nl><ucel><fcel>B<nl>",
  "<fcel>A",
  "<fcel>A<nl><fcel>B<fcel>C<nl>",
]) {
  assert.ok(show(invalid).errors > 0, invalid);
  assert.ok(
    result.textContent.includes(invalid.trim()),
    "Invalid table must remain visible",
  );
  assert.ok(document.getElementById("notice").textContent);
}
assert.equal(show("\\badcommand", true).errors, 1);
assert.ok(result.textContent.includes("\\badcommand"));
assert.equal(show("\\frac{1}{2}", true).formulas, 1);
assert.equal(show("`$literal$` and \\$escaped").formulas, 0);
show(
  '<script>window.pwned=true</script>\n\n<img src="https://evil.test/x" onerror="alert(1)">\n\n[link](javascript:alert(1))\n\n![image](https://evil.test/a.png)',
);
assert.equal(
  result.querySelectorAll("script,img,iframe,a,[onerror]").length,
  0,
);
assert.equal(window.pwned, undefined);
assert.ok(result.textContent.includes("<script>"));
assert.equal(
  show(String.raw`正文\[\frac{1}{\sqrt{2\pi\sigma^2}}\]说明\((f*g)(z)\)`)
    .formulas,
  2,
);
assert.equal(result.querySelectorAll("annotation")[1].textContent, "(f*g)(z)");
assert.equal(show("$$x^2$$ and $y_1$").formulas, 2);
assert.equal(show("unfinished \\[x").formulas, 0);
for (const latex of [
  String.raw`\begin{array}{l}x^2 \\ y_1\end{array}`,
  String.raw`\mathbf{S}_{[t]}^{r}=\sum_{i=1}^{r}\boldsymbol{k}_i\tag{6}`,
  String.raw`\mathbb{R}^{d\times d}`,
]) {
  const formula = show(latex, true);
  assert.equal(formula.errors, 0);
  assert.equal(formula.formulas, 1);
}
const realText = fs.readFileSync(
  "checks/dense-equations-document-precision-q6.txt",
  "utf8",
);
// 固定真实样本的预期值，避免按被测解析逻辑重新生成答案。
const expectedMath = 31;
const realStats = show(realText);
assert.equal(
  realStats.errors,
  0,
  "Existing real OCR output must render without errors",
);
assert.equal(
  realStats.formulas,
  expectedMath,
  "Real OCR formula boundaries changed",
);
show("");
assert.ok(result.querySelector(".empty"));
console.log(
  "PASS: Markdown structure, formula/code separation, OTSL spans, mixed tables, invalid fallback, untrusted HTML and empty preview",
);
