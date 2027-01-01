/*
 * 第 141 项：把「状态 → 按钮可用性 / 进度条形态」的判定抽成纯函数。
 *
 * 为什么要单独一个文件：第 140 项那四条改动全在内联 JS 里，只能靠"跑一轮 + 读 DOM + 看图"
 * 验，没有回归网。判定逻辑本身是纯的（输入状态，输出布尔与文案），抽出来就能用 node 直接测，
 * 页面仍然调用同一份实现 —— 测的就是线上跑的那份，不是另写一份复制品。
 */
(function (root, factory) {
    if (typeof module === 'object' && module.exports) {
        module.exports = factory();
    } else {
        root.ConsoleState = factory();
    }
})(typeof self !== 'undefined' ? self : this, function () {
    'use strict';

    // 服务端把枚举序列化成数字（Idle=0 … Error=6），这里做唯一的映射来源
    var STATUS_NAMES = ['Idle', 'Running', 'Paused', 'Stopping', 'Stopped', 'Completed', 'Error'];

    var CONTROL_ACTIONS = ['start', 'pause', 'resume', 'stop'];

    /**
     * 状态 → 四个控制动作是否可用。
     *
     * start 只在这轮没在跑时开放：control/start 的语义是"开新一轮"，
     * 运行/暂停中点它会把正在跑的这一轮静默换掉。
     *
     * 连接断了的时候一切判定都让位：按钮点下去只会抛错，按住它才是真话。
     */
    var AVAILABILITY = {
        Idle: { start: true, pause: false, resume: false, stop: false },
        Stopped: { start: true, pause: false, resume: false, stop: false },
        Completed: { start: true, pause: false, resume: false, stop: false },
        Error: { start: true, pause: false, resume: false, stop: false },
        Running: { start: false, pause: true, resume: false, stop: true },
        Paused: { start: false, pause: false, resume: true, stop: true },
        // 停止已发出、还没落地：四个都不该再接新指令
        Stopping: { start: false, pause: false, resume: false, stop: false },
    };

    var LINK_ONLINE = 'online';

    /** 连接状态 → 给人看的说明；在线时为空串。 */
    var LINK_TEXTS = {
        online: '',
        reconnecting: '与服务端的连接已断开，正在重连…',
        offline: '与服务端断开，正在重试…',
    };

    var LINK_LABELS = {
        online: '已连接',
        reconnecting: '重连中',
        offline: '已断开',
    };

    function statusName(value) {
        if (typeof value === 'number') {
            return STATUS_NAMES[value] || 'Unknown';
        }

        return value || 'Unknown';
    }

    /**
     * 取某个状态的可用性矩阵；未知状态退回 Idle（"把控制权交回给人"比"全禁用"更安全，
     * 否则任何新状态都会让页面失去所有出口）。
     */
    function availability(status, link) {
        if (link && link !== LINK_ONLINE) {
            return { start: false, pause: false, resume: false, stop: false };
        }

        return AVAILABILITY[statusName(status)] || AVAILABILITY.Idle;
    }

    /**
     * 禁用时给人看的原因。可用时返回空串，页面据此清掉 title。
     */
    function disabledHint(status, action, link) {
        if (link && link !== LINK_ONLINE) {
            return LINK_TEXTS[link] || LINK_TEXTS.offline;
        }

        var name = statusName(status);

        switch (action) {
            case 'start':
                return name === 'Running' || name === 'Paused'
                    ? '正在跑这一轮；要重开先停止'
                    : '正在停止，等它落地';
            case 'stop':
                return name === 'Idle' || name === 'Stopped' || name === 'Completed'
                    ? '这一轮已经结束，没有可停的'
                    : '正在停止，等它落地';
            case 'pause':
                return name === 'Paused' ? '已经暂停了' : '只有运行中才能暂停';
            default:
                return name === 'Running' ? '没有暂停，谈不上继续' : '当前状态不能继续';
        }
    }

    /**
     * 状态 + 本轮计数 → 进度条形态。
     *
     * 关键在 done 与 running 必须长得不一样：原算法 processed/(processed+discovered)
     * 在队列抓空时恒等 100%，跑完与卡住同形。
     *
     * @returns {{state: string, percent: number, label: string}} state ∈ idle|running|paused|done
     */
    function progress(status, processed, queued) {
        var name = statusName(status);
        var done = Math.max(0, Math.floor(Number(processed) || 0));
        var waiting = Math.max(0, Math.floor(Number(queued) || 0));
        var total = done + waiting;
        var percent = total > 0 ? Math.min(100, Math.round((done / total) * 100)) : 0;

        if (name === 'Running' || name === 'Paused') {
            return {
                state: name === 'Paused' ? 'paused' : 'running',
                percent: percent,
                label: name === 'Paused' ? '已暂停在 ' + percent + '%' : percent + '%',
            };
        }

        if (done > 0) {
            // 文案不带数字：左边图例已经有「本轮已处理 N」，再写一个会和它抢"哪个才是条数"
            return {
                state: 'done',
                percent: 100,
                label: name === 'Stopping' ? '正在停止…' : '本轮已结束',
            };
        }

        return {
            state: 'idle',
            percent: 0,
            label: name === 'Stopping' ? '正在停止…' : '尚未开始',
        };
    }

    /**
     * 已抓取网址表的同行合并。
     *
     * 同一页面会推多次 CrawlCompleted：先来的一条只带 url（表格里就是「未知 / N/A」），
     * 后面那条才带 content-type 与 content-length；原实现每来一条就插一行，
     * 于是同一 URL 在表里占两行，一行是空壳。这里按 URL 合成一行，字段取到就更新、取不到就留旧值。
     *
     * @param {object|null} prev 表里已有的那一行（可为空）
     * @param {object} next 这次事件带的值（已规范成 url/success/contentType/contentLength）
     * @returns {{url: string, success: boolean, contentType: string, contentLength: number}}
     */
    function mergeUrlRow(prev, next) {
        var base = prev || {};
        var incoming = next || {};

        var url = incoming.url || base.url || '';
        var success = typeof incoming.success === 'boolean'
            ? incoming.success
            : (typeof base.success === 'boolean' ? base.success : true);
        var contentType = incoming.contentType || base.contentType || '';
        // 0 与缺省都算"这次没说"，别拿它盖掉已有的字节数
        var contentLength = (typeof incoming.contentLength === 'number' && incoming.contentLength > 0)
            ? incoming.contentLength
            : (typeof base.contentLength === 'number' ? base.contentLength : 0);

        return {
            url: url,
            success: success,
            contentType: contentType,
            contentLength: contentLength,
        };
    }

    return {
        STATUS_NAMES: STATUS_NAMES,
        CONTROL_ACTIONS: CONTROL_ACTIONS,
        LINK_TEXTS: LINK_TEXTS,
        LINK_LABELS: LINK_LABELS,
        statusName: statusName,
        availability: availability,
        disabledHint: disabledHint,
        progress: progress,
        mergeUrlRow: mergeUrlRow,
    };
});
