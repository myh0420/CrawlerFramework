// 第 145 项：打印样式的回归网。
// 跑法：node --test（CI 里也是这条）
// 测的是 CrawlerMonitor/wwwroot/css/console.css 的 @media print 段 —— 页面引用的就是这一份。
//
// 为什么值得锁：print 段里凡是「先给容器设 break-inside: avoid、后面再挑几个选择器放回 auto」的写法，
// 漏一个选择器就会让整块内容被推到下一页，纸上第一页只剩标题 —— 这个故障在真 PDF 里才看得见，
// 屏幕上完全正常。第 145 项的「字段抽取多一张白纸」就是这么来的：放回 auto 的那组漏了 .panel。

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const here = dirname(fileURLToPath(import.meta.url));
const cssPath = join(here, '..', '..', 'CrawlerMonitor', 'wwwroot', 'css', 'console.css');
const css = readFileSync(cssPath, 'utf8');

/** 取出最后一个 @media print 的规则体（花括号配对，不靠缩进）。 */
function printBlock(source) {
    const at = source.lastIndexOf('@media print');
    assert.ok(at >= 0, 'console.css 里找不到 @media print');
    let i = source.indexOf('{', at);
    const start = i;
    let depth = 0;
    for (; i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}') {
            depth--;
            if (depth === 0) break;
        }
    }
    return source.slice(start + 1, i);
}

/** 把一个属性在 print 段里「最终生效」的值查出来：取最后一个命中该选择器的声明。 */
function lastDeclared(block, selector, property) {
    const clean = block.replace(/\/\*[\s\S]*?\*\//g, '');
    let value = null;
    const ruleRe = /([^{}]+)\{([^{}]*)\}/g;
    let m;
    while ((m = ruleRe.exec(clean)) !== null) {
        const selectors = m[1].split(',').map((s) => s.trim());
        if (!selectors.includes(selector)) continue;
        for (const decl of m[2].split(';')) {
            const idx = decl.indexOf(':');
            if (idx < 0) continue;
            if (decl.slice(0, idx).trim() === property) {
                value = decl.slice(idx + 1).trim();
            }
        }
    }
    return value;
}

test('打印时 .panel 允许跨页（放回 auto 的那组不能漏掉它）', () => {
    const v = lastDeclared(printBlock(css), '.panel', 'break-inside');
    assert.equal(v, 'auto !important',
        '.panel 的最终 break-inside 必须是 auto：Config 的页签容器就是 .tab-content.panel，' +
        '设成 avoid 会把整块表单推到第 2 页，第 1 页只剩标题和页签');
});

test('打印时 .card / .table-wrap 也允许跨页', () => {
    const b = printBlock(css);
    assert.equal(lastDeclared(b, '.card', 'break-inside'), 'auto !important');
    assert.equal(lastDeclared(b, '.table-wrap', 'break-inside'), 'auto !important');
});

test('打印时表格行不被撕开（跨页只允许发生在行与行之间）', () => {
    assert.equal(lastDeclared(printBlock(css), 'tbody tr', 'break-inside'), 'avoid !important');
});

test('打印时配置页容器的内边距收紧，否则最长的那页会溢出十几个像素', () => {
    const padding = lastDeclared(printBlock(css), '.config-panel', 'padding');
    assert.ok(padding, '.config-panel 在 print 段里应该有一条 padding 覆盖');
    const top = parseFloat(padding);
    assert.ok(top <= 12,
        `配置页在纸上的上内边距应 ≤12px（实测 20px 时「字段抽取」溢出 15px、多出一张纸），当前是 ${padding}`);
});

test('打印时隐藏交互元素（按钮条、导航、皮肤切换）', () => {
    const b = printBlock(css);
    const clean = b.replace(/\/\*[\s\S]*?\*\//g, '');
    const hidden = new Set();
    const ruleRe = /([^{}]+)\{([^{}]*)\}/g;
    let m;
    while ((m = ruleRe.exec(clean)) !== null) {
        if (!/display:\s*none\s*!important/.test(m[2])) continue;
        for (const s of m[1].split(',').map((x) => x.trim())) hidden.add(s);
    }
    for (const sel of ['.app-nav', '.config-actions', '.skin-switch', '.no-print']) {
        assert.ok(hidden.has(sel), `${sel} 在打印时应隐藏`);
    }
});

test('打印纸张固定为 A4', () => {
    // 第 146 项：@page 只给 margin 时，Chromium/Edge 按自己的默认纸排（Letter，215.9×279.4mm），
    // 而国内打印纸上基本都是 A4（210×297mm）。两种纸的可用高度差 67px，分页位置就不一样。
    const size = lastDeclared(printBlock(css), '@page', 'size');
    assert.equal(String(size).toUpperCase(), 'A4',
        '@page 必须写明 size: A4 —— 不写就是浏览器默认纸（Letter），拿 A4 打出来会和看到的排版不一致');
});

test('打印时卡片头与表头一样换成浅底黑字', () => {
    // 第 146 项：.card-header 是 div、不在原来那串「h1/h2/h3/p/span/…」换色清单里，
    // 纸上沿用皮肤的浅灰蓝，实测「重试策略」那行几乎看不见。
    const color = lastDeclared(printBlock(css), '.card-header', 'color');
    assert.ok(color && /#111|#000|black|rgb\(17,\s*17,\s*17\)/i.test(color),
        `.card-header 在纸上必须是深色字（当前 ${color}）`);
});

test('打印时规则表的「删」列不出现（纸上点不了，还占宽度）', () => {
    const b = printBlock(css);
    assert.equal(lastDeclared(b, '#parsing table td:last-child', 'display'), 'none !important');
    assert.equal(lastDeclared(b, '#parsing table th:last-child', 'display'), 'none !important');
});
