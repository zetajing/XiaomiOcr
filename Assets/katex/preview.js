/* OCR 为不可信输入：只使用 Marked 分词结果创建受控 DOM，禁止直接注入 HTML。 */
(() => {
  "use strict";
  const parser = new marked.Marked({ gfm: true });
  const tags = /<(fcel|ecel|lcel|ucel|xcel|nl)>/g;

  function readMath(source) {
    const match =
      /^(?:\\\[([\s\S]*?)\\\]|\$\$([\s\S]*?)\$\$|\\\(([\s\S]*?)\\\)|\$(?!\$)([^$\r\n]+)\$(?!\$))/.exec(
        source,
      );
    if (match)
      return {
        type: "math",
        raw: match[0],
        text: match.slice(1).find((value) => value !== undefined),
        display: match[1] !== undefined || match[2] !== undefined,
      };
  }

  function readOtsl(source) {
    if (!/^(?:<table>\s*)?<(?:fcel|ecel|lcel|ucel|xcel|nl)>/.test(source))
      return;
    let end = 0;
    if (source.startsWith("<table>")) {
      const closing = source.indexOf("</table>");
      end = closing >= 0 ? closing + 8 : source.search(/\n\s*\n/);
    } else {
      const markers = [...source.matchAll(tags)];
      for (let index = 0; index < markers.length; index++) {
        const marker = markers[index];
        if (marker[1] !== "nl") continue;
        end = marker.index + marker[0].length;
        if (
          source.slice(end, markers[index + 1]?.index ?? source.length).trim()
        )
          break;
      }
    }
    // 不完整表格也保留原文，由校验器给出提示。
    if (end <= 0)
      end =
        source.indexOf("\n\n") >= 0 ? source.indexOf("\n\n") : source.length;
    return { type: "otsl", raw: source.slice(0, end) };
  }

  parser.use({
    extensions: [
      {
        name: "math",
        level: "inline",
        start: (source) => source.search(/\\[([]|\$/),
        tokenizer: readMath,
      },
      {
        name: "displayMath",
        level: "block",
        start: (source) => source.search(/(?:^|\n)(?:\\\[|\$\$)/),
        tokenizer(source) {
          const token = readMath(source);
          if (token?.display) return { ...token, type: "displayMath" };
        },
      },
      {
        name: "otsl",
        level: "block",
        start: (source) =>
          source.search(
            /(?:^|\n)(?:<table>\s*)?<(?:fcel|ecel|lcel|ucel|xcel|nl)>/,
          ),
        tokenizer: readOtsl,
      },
    ],
  });

  // 物理网格位置指向合并单元格起点，最后校验矩形，避免错误合并丢失内容。
  function parseOtsl(raw) {
    const text = raw.replace(/^<table>\s*/, "").replace(/\s*<\/table>$/, "");
    const markers = [...text.matchAll(tags)],
      rows = [],
      origins = [];
    let row = [];
    if (
      !markers.length ||
      markers.length > 10000 ||
      text.slice(0, markers[0].index).trim()
    )
      throw Error("表格为空或过大");
    for (let index = 0; index < markers.length; index++) {
      const marker = markers[index],
        type = marker[1];
      const content = text
        .slice(
          marker.index + marker[0].length,
          markers[index + 1]?.index ?? text.length,
        )
        .trim();
      if (type === "nl") {
        if (content || !row.length) throw Error("行结束标记无效");
        rows.push(row);
        row = [];
        continue;
      }
      if (type !== "fcel" && content) throw Error("非内容单元格含有文字");
      const column = row.length;
      let cell;
      if (type === "fcel" || type === "ecel") {
        cell = {
          text: content,
          row: rows.length,
          column,
          rowspan: 1,
          colspan: 1,
        };
        origins.push(cell);
      } else if (type === "lcel") {
        cell = row[column - 1];
        if (!cell || cell.row !== rows.length) throw Error("横向合并缺少起点");
      } else {
        cell = rows[rows.length - 1]?.[column];
        if (
          !cell ||
          (type === "ucel" && cell.column !== column) ||
          (type === "xcel" && row[column - 1] !== cell)
        )
          throw Error("纵向合并缺少对应起点");
      }
      cell.rowspan = Math.max(cell.rowspan, rows.length - cell.row + 1);
      cell.colspan = Math.max(cell.colspan, column - cell.column + 1);
      row.push(cell);
    }
    if (row.length) throw Error("表格最后一行缺少 <nl>");
    if (!rows.length || rows.some((cells) => cells.length !== rows[0].length))
      throw Error("各行列数不一致");
    for (const cell of origins) {
      for (
        let rowIndex = cell.row;
        rowIndex < cell.row + cell.rowspan;
        rowIndex++
      ) {
        for (
          let column = cell.column;
          column < cell.column + cell.colspan;
          column++
        ) {
          if (rows[rowIndex]?.[column] !== cell)
            throw Error("合并区域不是完整矩形");
        }
      }
    }
    return rows;
  }

  function element(tag, text) {
    const node = document.createElement(tag);
    if (text !== undefined) node.textContent = text;
    return node;
  }

  window.showDocument = function (text, formulaOnly = false) {
    const result = document.getElementById("result");
    result.replaceChildren();
    let errors = 0,
      formulas = 0,
      tables = 0;
    function fallback(parent, raw, reason) {
      errors++;
      const node = element("pre", raw);
      node.className = "parse-error";
      node.title = reason;
      parent.append(node);
    }
    function math(parent, token) {
      formulas++;
      const node = element(token.type === "displayMath" ? "div" : "span");
      if (token.display) node.className = "formula";
      parent.append(node);
      try {
        katex.render(token.text.trim(), node, {
          displayMode: token.display,
          throwOnError: true,
          trust: false,
          strict: "ignore",
          maxExpand: 1000,
          output: "htmlAndMathml",
        });
        node.title = token.text;
      } catch (error) {
        errors++;
        node.className += " formula-error";
        node.textContent = token.raw;
        node.title = error.message;
      }
    }
    function otsl(parent, raw) {
      try {
        const rows = parseOtsl(raw),
          wrapper = element("div"),
          table = element("table");
        wrapper.className = "table-scroll";
        rows.forEach((cells, rowIndex) => {
          const row = element("tr");
          table.append(row);
          cells.forEach((cell, column) => {
            if (cell.row !== rowIndex || cell.column !== column) return;
            const node = element("td");
            node.rowSpan = cell.rowspan;
            node.colSpan = cell.colspan;
            render(node, parser.lexer(cell.text));
            row.append(node);
          });
        });
        wrapper.append(table);
        parent.append(wrapper);
        tables++;
      } catch (error) {
        fallback(parent, raw, error.message);
      }
    }
    function render(parent, tokens) {
      for (const token of tokens) {
        if (token.type === "space" || token.type === "def") continue;
        if (token.type === "math" || token.type === "displayMath") {
          math(parent, token);
          continue;
        }
        if (token.type === "otsl") {
          otsl(parent, token.raw);
          continue;
        }
        if (token.type === "code") {
          if (
            /^(?:otsl|table)$/i.test(token.lang ?? "") ||
            (!token.lang && readOtsl(token.text))
          )
            otsl(parent, token.text);
          else {
            const pre = element("pre");
            pre.append(element("code", token.text));
            parent.append(pre);
          }
          continue;
        }
        if (token.type === "table") {
          const wrapper = element("div"),
            table = element("table");
          wrapper.className = "table-scroll";
          const head = element("thead"),
            body = element("tbody");
          table.append(head, body);
          [token.header, ...token.rows].forEach((cells, rowIndex) => {
            const row = element("tr");
            (rowIndex ? body : head).append(row);
            cells.forEach((cell) => {
              const node = element(rowIndex ? "td" : "th");
              render(node, cell.tokens);
              row.append(node);
            });
          });
          wrapper.append(table);
          parent.append(wrapper);
          tables++;
          continue;
        }
        if (token.type === "list") {
          const list = element(token.ordered ? "ol" : "ul");
          if (token.ordered) list.start = token.start;
          for (const item of token.items) {
            const node = element("li");
            if (item.task)
              node.append(document.createTextNode(item.checked ? "☑ " : "☐ "));
            render(node, item.tokens);
            list.append(node);
          }
          parent.append(list);
          continue;
        }
        const names = {
          heading: "h" + token.depth,
          paragraph: "p",
          blockquote: "blockquote",
          strong: "strong",
          em: "em",
          del: "del",
          codespan: "code",
          br: "br",
          hr: "hr",
          link: "span",
        };
        const tag = names[token.type];
        if (tag) {
          const node = element(tag);
          if (token.tokens) render(node, token.tokens);
          else if (token.text) node.textContent = token.text;
          parent.append(node);
          continue;
        }
        if (token.type === "text" && token.tokens) render(parent, token.tokens);
        else
          parent.append(
            document.createTextNode(
              token.type === "html" || token.type === "image"
                ? token.raw
                : (token.text ?? token.raw ?? ""),
            ),
          );
      }
    }
    try {
      if (formulaOnly && text.trim() && !/\\[([]|\$/.test(text))
        math(result, { text, raw: text, display: true, type: "displayMath" });
      else render(result, parser.lexer(text));
    } catch (error) {
      result.replaceChildren();
      fallback(result, text, error.message);
    }
    if (!result.textContent.trim()) {
      const hint = element("p", "识别后在这里查看正文和公式。");
      hint.className = "empty";
      result.append(hint);
    }
    document.getElementById("notice").textContent = errors
      ? errors + " 处公式或表格无法排版，已保留原文；可悬停查看原因。"
      : "";
    return { errors, formulas, tables };
  };
})();
