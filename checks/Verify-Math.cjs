const fs = require('node:fs');
const path = require('node:path');
const katex = require('../Assets/katex/katex.min.js');
const parts = JSON.parse(fs.readFileSync(path.join(__dirname,'math-blocks.json'),'utf8'));
let count=0;
for (const part of parts.filter(p=>p.IsMath)) {
  const html = katex.renderToString(part.Text,{displayMode:part.IsDisplay,throwOnError:true,trust:false,strict:'ignore',maxExpand:1000});
  if (!html.includes('katex')) throw Error('Missing math output');
  count++;
}
if(count<2) throw Error('Too few real OCR formulae checked');
for (const latex of ['\\begin{array}{l}x^2 \\\\ y_1\\end{array}', '\\mathbf{S}_{[t]}^{r}=\\sum_{i=1}^{r}\\boldsymbol{k}_i\\tag{6}', '\\mathbb{R}^{d\\times d}'])
  katex.renderToString(latex,{displayMode:true,throwOnError:true,trust:false});
console.log(`PASS: ${count} real OCR formulae rendered, including matrices, bold symbols and equation numbering`);
