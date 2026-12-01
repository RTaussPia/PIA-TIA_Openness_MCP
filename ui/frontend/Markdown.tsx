import { Fragment, type ReactNode } from "react";

const fence = /^ {0,3}(\x60{3,}|~{3,})(?:[ \t]*([^\s]+)(?:[ \t]+.*)?)?[ \t]*$/;
const heading = /^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$/;
const listItem = /^( *)([-+*]|\d+[.)])\s+(.+)$/;
const rule = /^ {0,3}(?:(?:\*\s*){3,}|(?:-\s*){3,}|(?:_\s*){3,})$/;
const quote = /^ {0,3}> ?/;
const token = /(?<escape>\\[\\\x60*_~[\](){}/#.!|+>-])|(?<break> {2,}\n|\\\n)|(?<codeFence>\x60+)(?<code>[^\n]*?)\k<codeFence>(?!\x60)|(?<image>!)?\[(?<label>[^\]\n]+)\]\((?<url>[^\s)]+)(?: +"[^"\n]*")?\)|(?<marker>\*\*\*|___|\*\*|__|~~|\*|_)(?<styled>[^\n]+?)\k<marker>/g;

function safeUrl(value: string) {
  try {
    const url = new URL(value);
    return ["https:", "http:", "mailto:"].includes(url.protocol) ? url.href : "";
  } catch { return ""; }
}

function inline(text: string, depth = 0): ReactNode[] {
  if (depth >= 8) return [text];
  const result: ReactNode[] = [];
  let offset = 0;
  for (const match of text.matchAll(token)) {
    const index = match.index;
    const data = match.groups!;
    if (index > offset) result.push(text.slice(offset, index));
    offset = index + match[0].length;
    if (data.escape) result.push(data.escape.slice(1));
    else if (data.break) result.push(<br key={index} />);
    else if (data.codeFence) {
      const code = /^ .* $/.test(data.code) && /\S/.test(data.code) ? data.code.slice(1, -1) : data.code;
      result.push(<code key={index}>{code}</code>);
    } else if (data.url) {
      const href = safeUrl(data.url);
      if (href && !data.image) result.push(<a key={index} href={href} target="_blank" rel="noopener noreferrer">{inline(data.label, depth + 1)}</a>);
      else result.push(data.image ? data.label : match[0]);
    } else if (data.marker) {
      const styled = data.styled;
      const withinWord = data.marker.startsWith("_") &&
        ((index > 0 && /[\p{L}\p{N}]/u.test(text[index - 1])) || /[\p{L}\p{N}]/u.test(text[offset] ?? ""));
      if (withinWord || styled.trim() !== styled) result.push(match[0]);
      else {
        const content = inline(styled, depth + 1);
        result.push(data.marker === "~~" ? <del key={index}>{content}</del> :
          data.marker.length === 3 ? <strong key={index}><em>{content}</em></strong> :
          data.marker.length === 2 ? <strong key={index}>{content}</strong> : <em key={index}>{content}</em>);
      }
    }
  }
  result.push(text.slice(offset));
  return result;
}

function cells(line: string) {
  return line.trim().replace(/^\||(?<!\\)\|$/g, "").split(/(?<!\\)\|/).map(cell => cell.trim());
}

function tableHeader(line: string, divider: string) {
  if (!line.includes("|")) return null;
  const columns = cells(line);
  const separators = cells(divider);
  return columns.length === separators.length && separators.every(value => /^:?-{3,}:?$/.test(value))
    ? { columns, separators } : null;
}

function startsBlock(line: string, next: string) {
  return fence.test(line) || heading.test(line) || rule.test(line) || quote.test(line) ||
    listItem.test(line) || tableHeader(line, next) !== null;
}

function blocks(lines: string[], depth = 0): ReactNode[] {
  if (depth >= 8) return [<p key="text">{lines.join("\n")}</p>];
  const result: ReactNode[] = [];
  let index = 0;
  while (index < lines.length) {
    const line = lines[index];
    const key = index++;
    if (line.trim() === "") continue;
    const opener = fence.exec(line);
    if (opener) {
      const code: string[] = [];
      const closes = new RegExp("^ {0,3}" + opener[1][0] + "{" + opener[1].length + ",}\\s*$");
      while (index < lines.length && !closes.test(lines[index])) code.push(lines[index++]);
      if (index < lines.length) index++;
      result.push(<div key={key} className="code-block">
        {opener[2] && <div className="code-language">{opener[2]}</div>}
        <pre><code>{code.join("\n")}</code></pre>
      </div>);
      continue;
    }
    const title = heading.exec(line);
    const underline = /^ {0,3}(=+|-+)\s*$/.exec(lines[index] ?? "");
    if (title || (underline && !startsBlock(line, "") && !line.includes("|"))) {
      const level = title ? title[1].length : underline![1][0] === "=" ? 1 : 2;
      const Heading = (["h2", "h3", "h4", "h5", "h6", "h6"] as const)[level - 1];
      result.push(<Heading key={key}>{inline(title ? title[2] : line.trim())}</Heading>);
      if (!title) index++;
      continue;
    }
    if (rule.test(line)) {
      result.push(<hr key={key} />);
      continue;
    }
    if (quote.test(line)) {
      const quoted = [line.replace(quote, "")];
      while (index < lines.length && quote.test(lines[index])) quoted.push(lines[index++].replace(quote, ""));
      result.push(<blockquote key={key}>{blocks(quoted, depth + 1)}</blockquote>);
      continue;
    }
    const firstItem = listItem.exec(line);
    if (firstItem) {
      const ordered = /^\d/.test(firstItem[2]);
      const indent = firstItem[1].length;
      const items: ReactNode[] = [];
      let itemLine = key;
      let item: RegExpExecArray | null = firstItem;
      while (item && item[1].length === indent && /^\d/.test(item[2]) === ordered) {
        const content = [item[3]];
        const markerWidth = indent + item[2].length + 1;
        while (index < lines.length) {
          const next = lines[index];
          if (next.length - next.trimStart().length < markerWidth) break;
          content.push(next.slice(markerWidth));
          index++;
        }
        items.push(<li key={itemLine}>{blocks(content, depth + 1)}</li>);
        itemLine = index;
        item = listItem.exec(lines[index] ?? "");
        if (item && item[1].length === indent && /^\d/.test(item[2]) === ordered) index++;
      }
      result.push(ordered ? <ol key={key} start={Number.parseInt(firstItem[2], 10)}>{items}</ol> : <ul key={key}>{items}</ul>);
      continue;
    }
    const table = tableHeader(line, lines[index] ?? "");
    if (table) {
      index++;
      const rows: string[][] = [];
      while (index < lines.length && lines[index].includes("|") && cells(lines[index]).length === table.columns.length)
        rows.push(cells(lines[index++]));
      const alignment = table.separators.map(value => value.endsWith(":") ? value.startsWith(":") ? "center" : "right" : "left");
      result.push(<div className="markdown-table" key={key}><table>
        <thead><tr>{table.columns.map((cell, column) => <th key={column} scope="col" style={{ textAlign: alignment[column] }}>{inline(cell)}</th>)}</tr></thead>
        <tbody>{rows.map((row, rowIndex) => <tr key={rowIndex}>{row.map((cell, column) =>
          <td key={column} style={{ textAlign: alignment[column] }}>{inline(cell)}</td>)}</tr>)}</tbody>
      </table></div>);
      continue;
    }
    const paragraph = [line];
    while (index < lines.length && lines[index].trim() !== "" && !startsBlock(lines[index], lines[index + 1] ?? ""))
      paragraph.push(lines[index++]);
    result.push(<p key={key}>{inline(paragraph.join("\n"))}</p>);
  }
  return result;
}

export function Markdown({ source }: { source: string }) {
  const lines = source.replace(/\r\n?/g, "\n").split("\n");
  return <div className="markdown"><Fragment>{blocks(lines)}</Fragment></div>;
}
