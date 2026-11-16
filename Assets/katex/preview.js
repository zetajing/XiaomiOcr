/* OCR output is untrusted text. Only KaTeX with trust:false may create formula markup. */
window.showResult = function(parts) {
  const result = document.getElementById('result');
  result.replaceChildren();
  let paragraph = null, errors = 0;
  function getParagraph() {
    if (!paragraph) { paragraph = document.createElement('p'); result.append(paragraph); }
    return paragraph;
  }
  for (const part of parts) {
    if (!part.Text) continue;
    if (!part.IsMath) { getParagraph().append(document.createTextNode(part.Text)); continue; }
    const display = part.IsDisplay;
    const element = document.createElement(display ? 'div' : 'span');
    if (display) { element.className = 'formula'; paragraph = null; result.append(element); }
    else getParagraph().append(element);
    try {
      katex.render(part.Text, element, { displayMode:display, throwOnError:true, trust:false, strict:'ignore', maxExpand:1000, output:'htmlAndMathml' });
      element.title = part.Text;
    } catch (error) {
      errors++; element.className += ' formula-error'; element.textContent = part.Text;
    }
  }
  if (!result.textContent.trim()) { const hint = document.createElement('p'); hint.className='empty'; hint.textContent='识别后在这里查看正文和公式。'; result.append(hint); }
  document.getElementById('notice').textContent = errors ? errors+' 段公式无法排版，已保留原文。' : '';
  return { errors, formulas:parts.filter(p => p.IsMath).length };
};
