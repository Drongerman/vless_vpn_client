"""Check real Chromium JS and HTTP language output using only a loopback fake proxy."""
import html
import http.server
import json
import pathlib
import re
import subprocess
import threading


def verify_browser_languages(fixtures):
    chrome = pathlib.Path(r"C:\Program Files\Google\Chrome\Application\chrome.exe")
    if not chrome.is_file():
        raise RuntimeError("Chrome is required for the browser language integration checks")

    class Handler(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            accept = json.dumps(self.headers.get("Accept-Language", ""))
            page = ('<!doctype html><html><body><pre id="result"></pre><script>'
                    'document.getElementById("result").textContent=JSON.stringify({'
                    'language:navigator.language,languages:navigator.languages,accept:' + accept + '});'
                    '</script></body></html>').encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(page)))
            self.end_headers()
            self.wfile.write(page)

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        for country, locale in [("PL", "pl-PL"), ("KZ", "kk-KZ")]:
            args = [str(chrome), "--headless=new", "--dump-dom", "--disable-gpu",
                    "--disable-background-networking", "--disable-extensions", "--disable-quic",
                    "--no-first-run", "--no-default-browser-check",
                    "--user-data-dir=" + str(fixtures / country), "--lang=" + locale,
                    f"--proxy-server=http://127.0.0.1:{server.server_port}",
                    "http://language-test.invalid/"]
            result = subprocess.run(args, capture_output=True, encoding="utf-8", errors="replace", timeout=30,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            match = re.search(r'<pre id="result">(.*?)</pre>', result.stdout, re.S)
            if result.returncode or not match:
                raise AssertionError(f"Chrome language test failed for {country}: exit={result.returncode}; {result.stderr[-1000:]}")
            values = json.loads(html.unescape(match.group(1)))
            assert values["language"] == locale, values
            assert values["languages"][0] == locale, values
            assert values["accept"].startswith(locale), values
            assert not any(v.lower().startswith("ru") for v in values["languages"]), values
            print("PASS real Chrome languages and Accept-Language", country, values, flush=True)
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=3)
