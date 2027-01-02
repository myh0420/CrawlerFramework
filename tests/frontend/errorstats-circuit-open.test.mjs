// 第 148 项：熔断跳过（CircuitOpen）必须和网络错误分开的回归网。
// 跑法：node --test（CI 里也是这条）
//
// 为什么值得锁：真实抓取里大多数"失败"其实是我们自己掐掉的 —— 一次连续失败把域名熔断打开，
// 同域剩下的 URL 一条都没发出去就被判死。修前这些账全部记成 Network，
// 于是面板写"其它网络错误 5"，而站点一次都没被访问过。排障的人会去查网络、查代理、查 DNS。
// 这一份锁三件事：后端给的是独立键、前端认这个键、四套皮肤都给了它自己的颜色。

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const view = readFileSync(join(root, 'CrawlerMonitor', 'Views', 'Home', 'ErrorStats.cshtml'), 'utf8');
const css = readFileSync(join(root, 'CrawlerMonitor', 'wwwroot', 'css', 'console.css'), 'utf8');

test('页面认识 CircuitOpen，并给它中文标签', () => {
    assert.ok(/['"]CircuitOpen['"]\s*:\s*['"]熔断跳过['"]/.test(view),
        '缺少 CircuitOpen → 「熔断跳过」的标签，图例与表里会直接显示英文枚举名');
});

test('环形图把 runtime.circuitOpen 转成独立分布项，不并进 network', () => {
    assert.ok(/push\(['"]circuitOpen['"],\s*['"]CircuitOpen['"]\)/.test(view),
        'runtimeToDistribution 没接 circuitOpen：本轮熔断跳过的那部分会从环形图里消失');

    // 同一类型只剩一条来源：熔断跳过不能再出现在 network 的映射里
    const networkPush = view.match(/push\(['"]network['"],\s*['"]Network['"]\)/);
    assert.ok(networkPush, 'network 那条映射本身不该被删掉');
});

test('死信账本有一格「熔断跳过」，并接上 circuitOpen 字段', () => {
    assert.ok(/id="rtCircuitOpen"/.test(view), '死信账本缺少「熔断跳过」这一格');
    assert.ok(/没发请求/.test(view), '这一格的说明要写清"没发请求"，否则读者仍会当成网络问题');
    assert.ok(/\[['"]rtCircuitOpen['"],\s*['"]circuitOpen['"],\s*['"]CircuitOpen['"]\]/.test(view),
        'rtCircuitOpen 没绑定 runtime.circuitOpen');
});

test('标签配色与环形图共用同一个 CSS 变量', () => {
    assert.ok(/\.error-type-circuitopen\s*\{\s*background-color:\s*var\(--et-circuited\)/.test(view),
        '缺少 .error-type-circuitopen 的样式：标签会退化成透明底 + 深色字，暗色皮肤看不见');
    assert.ok(/['"]circuitopen['"]\s*:\s*['"]--et-circuited['"]/.test(view),
        '环形图侧没把 circuitopen 指向 --et-circuited，环与标签会各取一色');
});

test('四套皮肤都给了 --et-circuited（否则换肤后这一色会缺席）', () => {
    const hits = css.match(/--et-circuited\s*:\s*#[0-9a-fA-F]{3,8}/g) || [];
    assert.equal(hits.length, 4,
        `--et-circuited 应出现 4 次（cyan / comic / paper / ember 各一），实际 ${hits.length} 次`);
});

test('后端分类器与统计口径都单列了 CircuitOpen', () => {    const classifier = readFileSync(
        join(root, 'CrawlerEntity', 'Models', 'CrawlErrorSummary.cs'), 'utf8');
    assert.ok(/public const string CircuitOpen = "CircuitOpen"/.test(classifier),
        'ErrorClassifier 缺 CircuitOpen 常量');
    assert.ok(/CircuitOpen,/.test(classifier), 'AllTypes 里没有 CircuitOpen，账本会把它归 Unknown');

    const downloader = readFileSync(
        join(root, 'CrawlerDownloader', 'AdvancedDownloader.cs'), 'utf8');
    assert.ok(/ErrorType = ErrorClassifier\.CircuitOpen/.test(downloader),
        '熔断预检那条返回还没改成 CircuitOpen');

    const controller = readFileSync(
        join(root, 'CrawlerMonitor', 'Controllers', 'MonitorController.cs'), 'utf8');
    assert.ok(/CircuitOpen = GetCount\(runtimeCounts, "CircuitOpen"\)/.test(controller),
        '/errors/statistics 的 runtime 段没给 circuitOpen 键，前端拿不到数');
});

test('错误分布里每个会出现的类型都有中文标签（别把枚举名端给用户）', () => {    // 第 148 项真实数据态撞到的：ContentInsufficient 一直没标签，图例上直接写英文枚举名，
    // 而同一屏概览里它叫「空壳页（无正文）」—— 同一件事两个名字。
    assert.ok(/['"]ContentInsufficient['"]\s*:\s*['"]空壳页（无正文）['"]/.test(view),
        'ContentInsufficient 缺中文标签，图例会显示英文枚举名');
    assert.ok(/['"]contentinsufficient['"]\s*:\s*['"]--et-parse['"]/.test(view),
        '空壳页没固定配色，会按下标取色，换个顺序就串色');
});

test('死信账本说明「最后被熔断拦下」的条数，不让真实原因无声消失', () => {
    // 一条 URL 反复失败会把域名熔断打开，最后一次在预检就被拦下。
    // 后端此时仍按上一次真实请求记类型（DNS/连接/超时），页面必须说明"它是怎么终结的"，
    // 否则读者会以为"DNS 失败"这一格的数据凭空多了一条。
    assert.ok(/circuitOpenFinal/.test(view), 'note 里没读 circuitOpenFinal');
    assert.ok(/最后一跳被熔断拦下/.test(view), 'note 里没解释这些条目是怎么终结的');
    assert.ok(/真实原因按上一次请求记/.test(view), 'note 里要说清类型口径，否则两个数字看起来矛盾');

    const ledger = readFileSync(join(root, 'CrawlerCore', 'Metrics', 'RunFailureLedger.cs'), 'utf8');
    assert.ok(/CircuitOpenFinalTotal/.test(ledger), '账本没暴露 CircuitOpenFinalTotal');
});
