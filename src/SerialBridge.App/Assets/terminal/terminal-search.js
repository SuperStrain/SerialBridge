// 实时终端和日志回溯共用 xterm 的可见文本、坐标和高亮规则。
const TerminalSearch = (() => {
  const limit = 500;

  function visibleLine(buffer, first, end) {
    let text = '';
    for (let r = first; r < end; r++) text += buffer.getLine(r).translateToString(true);
    return text.toLowerCase();
  }

  function* occurrences(text, needle) {
    if (!needle) return;
    let at = 0;
    while ((at = text.indexOf(needle, at)) !== -1) {
      yield at;
      at += needle.length;
    }
  }

  // 命中按字符串偏移递增，只前进到所需的端点。保留宽字符、组合字符和
  // 大小写转换后多出的 UTF-16 单元，不为整行的每个字符分配坐标对象。
  function coordinates(buffer, cols, first, end) {
    let row = first, col = 0, offset = 0, cellEnd = 0;
    let line = buffer.getLine(row), remaining = line.translateToString(true).length;
    function position(at) {
      while (cellEnd <= at && row < end) {
        if (col === line.length || remaining <= 0) {
          if (++row === end) break;
          line = buffer.getLine(row);
          remaining = line.translateToString(true).length;
          col = 0;
          continue;
        }
        const cell = line.getCell(col++);
        if (!cell?.getWidth()) continue;
        const value = cell.getChars() || ' ';
        remaining -= value.length;
        cellEnd += value.toLowerCase().length;
        offset = row * cols + col - 1;
      }
      return offset;
    }
    return (at, length) => {
      const start = position(at);
      const last = position(at + length - 1);
      const width = buffer.getLine(Math.floor(last / cols)).getCell(last % cols).getWidth();
      return { row: Math.floor(start / cols), column: start % cols, width: last - start + width };
    };
  }

  // 回溯已有全历史计数，只需首批高亮和指定命中。实时终端还要支持全部
  // 结果导航，超出高亮上限的部分仅记录每个逻辑行的累计命中数。
  function scan(term, value, { countAll = false, target = null } = {}) {
    const buffer = term.buffer.active;
    const needle = value.toLowerCase();
    const matches = [], rows = [];
    let count = 0, selected = -1;
    for (let row = 0, logical = 0; needle && row < buffer.length; logical++) {
      const first = row;
      do { row++; } while (row < buffer.length && buffer.getLine(row)?.isWrapped);
      const wanted = target?.local === logical;
      if (!countAll && matches.length >= limit && !wanted) {
        if (!target || logical > target.local) break;
        continue;
      }
      const text = visibleLine(buffer, first, row);
      const before = count;
      let locate;
      for (const at of occurrences(text, needle)) {
        const current = wanted && count - before === target.occurrence;
        if (matches.length < limit || current) {
          if (current) {
            if (matches.length === limit) matches.pop();
            selected = matches.length;
          }
          locate ??= coordinates(buffer, term.cols, first, row);
          matches.push(locate(at, needle.length));
        }
        count++;
        if (!countAll && matches.length === limit && (!wanted || selected >= 0)) break;
      }
      if (countAll && count > limit && count !== before)
        rows.push({ first, end: row, before, count });
    }

    function get(index) {
      if (index < matches.length) return matches[index];
      let lo = 0, hi = rows.length;
      while (lo < hi) {
        const mid = (lo + hi) >>> 1;
        if (rows[mid].count <= index) lo = mid + 1;
        else hi = mid;
      }
      if (!rows[lo]) return;
      const { first, end, before } = rows[lo];
      let ordinal = before;
      for (const at of occurrences(visibleLine(buffer, first, end), needle))
        if (ordinal++ === index) return coordinates(buffer, term.cols, first, end)(at, needle.length);
    }
    return { matches, selected, count, get };
  }

  function highlights(term) {
    const normal = '#89B4FA2E', active = '#89B4FA59';
    let groups = [], current = -1, lastMatch = null;
    function dispose(parts) {
      for (const { decoration, marker } of parts) {
        decoration.dispose();
        marker.dispose();
      }
    }
    function clear() {
      groups.forEach(dispose);
      groups = [];
      current = -1;
      lastMatch = null;
    }
    function draw(match) {
      const buffer = term.buffer.active;
      const parts = [];
      let { row, column, width } = match;
      while (width > 0 && row < buffer.length) {
        const size = Math.min(width, term.cols - column);
        if (size <= 0) break;
        const marker = term.registerMarker(row - buffer.baseY - buffer.cursorY);
        if (marker) {
          const decoration = term.registerDecoration({ marker, x: column, width: size, height: 1 });
          if (decoration) {
            const part = { marker, decoration, color: normal };
            decoration.onRender(el => { el.style.backgroundColor = part.color; });
            parts.push(part);
          } else marker.dispose();
        }
        row++;
        column = 0;
        width -= size;
      }
      return parts;
    }
    function style(index, color) {
      for (const part of groups[index] || []) {
        part.color = color;
        const element = part.decoration.element;
        if (element) element.style.backgroundColor = color;
      }
    }
    function select(index, match) {
      const slot = limit - 1;
      style(Math.min(current, slot), normal);
      // 导航超过 500 个命中时临时替换最后一个高亮，回到范围内再恢复。
      if (index >= limit || current >= limit) {
        dispose(groups[slot]);
        groups[slot] = draw(index >= limit ? match : lastMatch);
      }
      current = index;
      style(Math.min(current, slot), active);
    }
    function show(result) {
      clear();
      groups = result.matches.map(draw);
      lastMatch = result.matches[limit - 1];
      select(result.selected, result.matches[result.selected]);
    }
    return { clear, show, select };
  }

  return { scan, visibleLine, occurrences, highlights };
})();
