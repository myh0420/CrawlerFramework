// 第 147 项：错误统计页「两个口径」的回归网。
// 跑法：node --test（CI 里也是这条）
//
// 为什么值得锁：这个页面同时显示两本账 ——
//   ① 落库历史（/api/monitor/errors/statistics 的扁平字段 + /errors/distribution）
//   ② 本进程死信（同一响应里的 runtime 段）
// HTTP/传输失败、熔断跳过从来不落库，所以真实抓取时 ① 往往是 0、② 才是真的。
// 只要渲染时不合并，页面就会出现「错误总数 0 / 错误率 0.00% / 暂无错误记录」压着「死信 7」的场面，
// 而截图以外的任何测试都看不出来。这里把「合并」「出处标注」「细分类型配色」钉住。

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const here = dirname(fileURLToPath(import.meta.url));
const viewPath = join(here, '..', '..', 'CrawlerMonitor', 'Views', 'Home', 'ErrorStats.cshtml');
const view = readFileSync(viewPath, 'utf8');

test('环形图合并运行期死信，不是只画落库历史', () => {
    assert.ok(/function runtimeToDistribution\s*\(/.test(view),
        '缺少 runtimeToDistribution：分布接口只有落库历史，不合并死信时真实抓取下环形图永远是空的');
    assert.ok(/runtimeToDistribution\(runtime\)/.test(view),
        'updateErrorDistribution 里没调用 runtimeToDistribution');
    // 两个口径不能直接相加成一个数：合并后要能说出各自分量
    assert.ok(/落库历史/.test(view) && /本轮死信/.test(view),
        '环形图标题旁必须写出「落库历史 X · 本轮死信 Y」两个分量');
});

test('传整份 statistics 时先取出 runtime（否则合并出来是 0）', () => {
    // 真实踩过的坑：调用处传的是整份 /errors/statistics，runtime 在 .runtime 上；
    // 不解这一层，pick(runtime,'network') 永远 undefined，图例 0 项、环心 0，
    // 而页面上死信账本照样显示 7 —— 看着像合并没写完。
    assert.ok(/function updateErrorDistribution\(distribution, statsOrRuntime\)/.test(view));
    assert.ok(/function updateRecentErrors\(recentErrors, statsOrRuntime\)/.test(view));
    const unwrap = /const runtime = \(statsOrRuntime && \(statsOrRuntime\.runtime \|\| statsOrRuntime\.Runtime\)\) \|\| statsOrRuntime;/g;
    assert.equal((view.match(unwrap) || []).length, 2,
        '两个渲染函数都要解一次 .runtime，写法保持一致');
});

test('最近错误表把死信并进来，并标出来源', () => {
    assert.ok(/runtimeRows\.concat\(historyRows\)/.test(view),
        '最近错误表应把本轮死信放前面、再拼历史');
    assert.ok(/<th>来源<\/th>/.test(view), '表头要有「来源」列');
    assert.ok(/error\.source === 'runtime' \? '本轮' : '历史'/.test(view),
        '来源列要区分「本轮」与「历史」');
    assert.ok(/colSpan = 7/.test(view) && /colspan="7"/.test(view),
        '空态行必须跟着改成 7 列，否则表头与空行错位');
});

test('空态自己说明理由，不留一块空白', () => {
    assert.ok(/id="ringEmptyHint"/.test(view), '环形图空态要有说明区');
    assert.ok(/deferredLive/.test(view) && /重投队列里等结果/.test(view),
        '0 条终局失败但重投队列非空时，必须把这件事说出来');
    assert.ok(/落库历史与本轮死信都为空/.test(view),
        '「暂无错误记录」的文案不能再说成只有历史口径');
});

test('细分错误类型的标签有配色（否则暗色皮肤下看不见）', () => {
    // 后端把失败拆成 DnsError / ConnectError / TlsError / TimeoutHeader / TimeoutBody / RateLimited，
    // 标签 class 随之变成 error-type-dnserror 这种；上面那组「一个类型一条规则」全落空，
    // 标签退化成透明底 + --et-ink 深色字，暗色皮肤下几乎不可见（真实抓取里的「超时·读正文」）。
    for (const sel of ['.error-type-dnserror', '.error-type-connecterror', '.error-type-tlserror',
        '.error-type-timeoutheader', '.error-type-timeoutbody', '.error-type-ratelimited']) {
        assert.ok(view.includes(sel), `缺少 ${sel} 的配色规则`);
    }
    // 配色映射要与环形图一致，不能标签一套、环一套
    assert.ok(/ERROR_TYPE_EXTRA_VARS/.test(view), '环形图侧要有细分类型的颜色映射');
});
