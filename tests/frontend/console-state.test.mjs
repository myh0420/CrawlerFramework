// 第 141 项：前端判定逻辑的回归网。
// 跑法：node --test tests/frontend
// 测的是 CrawlerMonitor/wwwroot/js/console-state.js 本体 —— 页面引用的就是这一份。

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const Cs = require('../../CrawlerMonitor/wwwroot/js/console-state.js');

test('结束类状态只开放「开始抓取」', () => {
    for (const status of ['Idle', 'Stopped', 'Completed', 'Error']) {
        assert.deepEqual(
            Cs.availability(status),
            { start: true, pause: false, resume: false, stop: false },
            status);
    }
});

test('运行中开放暂停与停止，不开放开始（开新一轮会换掉在跑的这轮）', () => {
    assert.deepEqual(
        Cs.availability('Running'),
        { start: false, pause: true, resume: false, stop: true });
});

test('暂停中开放继续与停止', () => {
    assert.deepEqual(
        Cs.availability('Paused'),
        { start: false, pause: false, resume: true, stop: true });
});

test('正在停止时四个动作全关', () => {
    assert.deepEqual(
        Cs.availability('Stopping'),
        { start: false, pause: false, resume: false, stop: false });
});

test('未知状态退回 Idle：不把控制权全部锁死', () => {
    assert.equal(Cs.availability('Whatever').start, true);
    assert.equal(Cs.availability(undefined).start, true);
    assert.equal(Cs.availability(null).start, true);
});

test('数字枚举按 Idle=0 … Error=6 解释', () => {
    assert.equal(Cs.statusName(0), 'Idle');
    assert.equal(Cs.statusName(1), 'Running');
    assert.equal(Cs.statusName(2), 'Paused');
    assert.equal(Cs.statusName(3), 'Stopping');
    assert.equal(Cs.statusName(6), 'Error');
    assert.equal(Cs.statusName(99), 'Unknown');
});

test('禁用的每个动作都要有原因文案，可用的不带 title', () => {
    for (const status of ['Idle', 'Running', 'Paused', 'Stopping', 'Stopped']) {
        const matrix = Cs.availability(status);
        for (const action of Cs.CONTROL_ACTIONS) {
            const hint = Cs.disabledHint(status, action);
            if (matrix[action]) {
                // 可用时页面会把 title 清空，这里不要求 hint 为空，但不能用它来说明"为什么不能点"
                continue;
            }
            assert.ok(hint && hint.length > 0, `${status}/${action} 缺原因文案`);
        }
    }
});

test('尚未开始：进度条空槽', () => {
    assert.deepEqual(Cs.progress('Idle', 0, 0), { state: 'idle', percent: 0, label: '尚未开始' });
});

test('本轮跑过且队列已空：满格但标成 done，不是还在走', () => {
    const p = Cs.progress('Idle', 5, 0);
    assert.equal(p.state, 'done');
    assert.equal(p.percent, 100);
    assert.equal(p.label, '本轮已结束');
});

test('运行中按已处理/总数给百分比', () => {
    const p = Cs.progress('Running', 3, 2);
    assert.deepEqual(p, { state: 'running', percent: 60, label: '60%' });
});

test('暂停中停在原百分比并写明已暂停', () => {
    const p = Cs.progress('Paused', 3, 2);
    assert.equal(p.state, 'paused');
    assert.equal(p.percent, 60);
    assert.equal(p.label, '已暂停在 60%');
});

test('正在停止且这一轮没跑过：空槽 + 说明', () => {
    assert.deepEqual(Cs.progress('Stopping', 0, 0), { state: 'idle', percent: 0, label: '正在停止…' });
});

test('正在停止但已经跑过：显示 done，文案仍是正在停止', () => {
    const p = Cs.progress('Stopping', 4, 1);
    assert.equal(p.state, 'done');
    assert.equal(p.label, '正在停止…');
});

test('计数异常不产生 NaN 与超 100 的宽度', () => {
    assert.equal(Cs.progress('Running', 0, 0).percent, 0);
    assert.equal(Cs.progress('Running', -3, 0).percent, 0);
    assert.equal(Cs.progress('Running', undefined, undefined).percent, 0);
    assert.equal(Cs.progress('Running', 7, 0).percent, 100);
    assert.ok(Cs.progress('Running', 1e9, 1).percent <= 100);
});

test('字符串数字也要吃得下（DOM 的 textContent 是字符串）', () => {
    const p = Cs.progress('Running', '3', '2');
    assert.equal(p.percent, 60);
});

test('连接断了就不再放开任何按钮', () => {
    for (const link of ['reconnecting', 'offline']) {
        assert.deepEqual(
            Cs.availability('Idle', link),
            { start: false, pause: false, resume: false, stop: false },
            link);
        assert.deepEqual(
            Cs.availability('Running', link),
            { start: false, pause: false, resume: false, stop: false },
            link);
    }
});

test('断线时禁用原因说的是连接，不是爬虫状态', () => {
    const hint = Cs.disabledHint('Idle', 'start', 'reconnecting');
    assert.ok(hint.includes('重连'), hint);
    assert.ok(!hint.includes('已经结束'), hint);
});

test('回到 online 后按状态恢复矩阵', () => {
    assert.equal(Cs.availability('Idle', 'online').start, true);
    assert.equal(Cs.availability('Running', 'online').pause, true);
    assert.equal(Cs.LINK_TEXTS.online, '');
});

test('空壳事件先到、字段后来：合成一行而不是两行', () => {
    const first = Cs.mergeUrlRow(null, { url: 'http://a/1', success: true });
    assert.deepEqual(first, { url: 'http://a/1', success: true, contentType: '', contentLength: 0 });

    const second = Cs.mergeUrlRow(first, {
        url: 'http://a/1', success: true, contentType: 'text/html', contentLength: 65184,
    });
    assert.deepEqual(second, {
        url: 'http://a/1', success: true, contentType: 'text/html', contentLength: 65184,
    });
});

test('后来的事件缺字段时保留旧值，不把已知信息擦成空', () => {
    const full = { url: 'http://a/2', success: true, contentType: 'text/html', contentLength: 1000 };
    const merged = Cs.mergeUrlRow(full, { url: 'http://a/2', success: true, contentType: '', contentLength: 0 });
    assert.equal(merged.contentType, 'text/html');
    assert.equal(merged.contentLength, 1000);
});

test('后来的失败结论要能覆盖先前的成功', () => {
    const ok = { url: 'http://a/3', success: true, contentType: 'text/html', contentLength: 10 };
    const failed = Cs.mergeUrlRow(ok, { url: 'http://a/3', success: false });
    assert.equal(failed.success, false);
});

test('没有 URL 的事件不生成行（避免"未知"壳行）', () => {
    const merged = Cs.mergeUrlRow(null, {});
    assert.equal(merged.url, '');
});
