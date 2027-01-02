"""第 147 项：本机靶场。目的不是压测，是造出「真实抓取数据态」。

要造出来的东西：
  · 密集成功页（首页 40 个链接 × depth 2，页面大小从几百 B 到 40 KB 都有，让 size 列有真数字）
  · Http         /e404 /e500
  · RateLimited  /e429
  · Parse        /gzipbad（声称 gzip、发的是明文 → 解压失败）
  · TimeoutHeader /slowheader（拖 9 秒不发头）
  · TimeoutBody   /slowbody（发出头 + 一半正文，然后卡住）
  · 空壳页        /empty（200、body 为 0）
  · ConnectError  由调用方把种子指到未监听端口
  · DnsError      由调用方把种子指到 .invalid 域名
storage / config / concurrency 这三类是后端内部状态，本机造不出来 —— 页面渲染那部分另走注入。
"""
import os
import sys
import tempfile
import time
import random
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

N_ROOTS = 40
CHILD_PER_ROOT = 3
random.seed(1470)

# 访问日志默认放临时目录；要指定就设环境变量 CRAWLER_ARENA_LOG。
# 这里不写死任何本机路径 —— 脚本是要进仓库给别人跑的。
LOG_PATH = os.environ.get("CRAWLER_ARENA_LOG") or os.path.join(
    tempfile.gettempdir(), "crawler-arena-access.log")

FILLER = "配置页在纸上和屏幕上是两回事。" * 40


def html_page(title, links, fill_bytes):
    pad = ""
    if fill_bytes > 0:
        chunk = FILLER
        while len(chunk.encode()) < fill_bytes:
            chunk += FILLER
        pad = "<p>" + chunk[:fill_bytes] + "</p>"
    li = "".join('<li><a href="%s">%s</a></li>' % (h, h) for h in links)
    body = ("<html><head><title>%s</title></head><body><h1>%s</h1>%s<ul>%s</ul></body></html>"
            % (title, title, pad, li))
    return body.encode("utf-8")


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def _log(self, code):
        try:
            with open(LOG_PATH, "a", encoding="utf-8") as f:
                f.write("%s %s\n" % (code, self.path))
        except Exception:
            pass

    def _send(self, code, body, ctype="text/html; charset=utf-8", extra=None):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        if extra:
            for k, v in extra.items():
                self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)
        self._log(code)

    def do_GET(self):
        p = self.path.split("?")[0].rstrip("/") or "/"
        try:
            if p in ("/", "/index"):
                links = ["/p%d.html" % i for i in range(1, N_ROOTS + 1)]
                self._send(200, html_page("靶场首页", links, 300))
            elif p == "/e404":
                self._send(404, b"<html><body>not found</body></html>")
            elif p == "/e500":
                self._send(500, b"<html><body>server boom</body></html>")
            elif p == "/e429":
                self._send(429, b"<html><body>too many requests</body></html>")
            elif p == "/gzipbad":
                self._send(200, b"definitely not gzip, just plain text" * 20,
                           extra={"Content-Encoding": "gzip"})
            elif p == "/empty":
                self._send(200, b"")
            elif p == "/slowheader":
                time.sleep(9)
                self._send(200, b"<html><body>late header</body></html>")
            elif p == "/slowbody":
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Content-Length", "6000")
                self.end_headers()
                self.wfile.write(b"<html><body>" + b"x" * 400)
                self.wfile.flush()
                time.sleep(9)
                try:
                    self.wfile.write(b"y" * 500)
                    self.wfile.flush()
                except Exception:
                    pass
            elif p.startswith("/p") and p.endswith(".html"):
                seg = p[len("/p"):-len(".html")]
                if "/" in seg:  # 子页
                    self._send(200, html_page("子页 " + seg,
                                              [], random.randint(200, 4000)))
                else:  # 一级页：给三类不同大小的正文，让 size 列不是清一色
                    i = int(seg)
                    size = [300, 1800, 9000, 38000][i % 4]
                    kids = ["/p%s/c%d.html" % (seg, k) for k in range(1, CHILD_PER_ROOT + 1)]
                    self._send(200, html_page("页 " + seg, kids, size))
            else:
                self._send(404, b"<html><body>no such path</body></html>")
        except BrokenPipeError:
            pass


if __name__ == "__main__":
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 5198
    srv = ThreadingHTTPServer(("127.0.0.1", port), Handler)
    print("arena on http://127.0.0.1:%d/" % port, flush=True)
    srv.serve_forever()
