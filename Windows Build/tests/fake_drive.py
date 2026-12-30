"""A pretend Google Drive for tests. Keeps everything in memory. POST /_fault sets problems, GET /_tree lists files."""
import datetime, hashlib, json, re, sys, threading, time, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlencode, urlparse

FOLDER = "application/vnd.google-apps.folder"
small = [0]
lock = threading.RLock()
files, sessions, made, served = {}, {}, set(), []
fault = dict(drop=0, err503=0, full=False, revoked=False, expire=False, corrupt=0, lose_reply=0, slow=0, rate=0, crowd=0, scope=True, many=False, cut=0, email="big@example.com", gone=0)
tok = [1]; codes = {}

def view(f):
    r = {k: f[k] for k in ("id", "name", "mimeType", "parents", "trashed")}
    r["modifiedTime"] = datetime.datetime.fromtimestamp(f.get("at", 0), datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"
    if f["mimeType"] != FOLDER:
        r.update(size=str(len(f["data"])), md5Checksum=hashlib.md5(f["data"]).hexdigest(), sha256Checksum=hashlib.sha256(f["data"]).hexdigest())
    return r

def path(f):
    p = f["parents"][0]
    return (path(files[p]) + "/" if p in files else "") + f["name"]

class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def out(self, code, body=None, headers={}):
        d = body if isinstance(body, bytes) else json.dumps(body).encode() if body is not None else b""
        self.send_response(code)
        for k, v in headers.items(): self.send_header(k, v)
        self.send_header("Content-Length", str(len(d))); self.end_headers(); self.wfile.write(d)
    def fail(self, code, reason, msg=""): self.out(code, {"error": {"code": code, "message": msg or reason, "errors": [{"reason": reason}]}})
    def body(self): return self.rfile.read(int(self.headers.get("Content-Length") or 0))
    def hang_up(self):
        self.close_connection = True
        import socket
        try: self.connection.shutdown(socket.SHUT_RDWR)
        except OSError: pass
    def take(self, k):
        with lock:
            if fault[k]: fault[k] -= 1; return True
    def authed(self):
        got = self.headers.get("Authorization")
        if got != f"Bearer t{tok[0]}" and not (fault["many"] and not fault["revoked"] and re.fullmatch(r"Bearer t\d+", got or "")): self.fail(401, "authError"); return False
        return True

    def do_GET(self):
        u = urlparse(self.path); q = {k: v[0] for k, v in parse_qs(u.query).items()}; p = u.path
        if p == "/_tree":
            with lock: return self.out(200, {"small": small[0], "live": sorted(path(f) for f in files.values() if not f["trashed"] and f["mimeType"] != FOLDER),
                "trashed": sorted(f["name"] for f in files.values() if f["trashed"]),
                "served": served, "folders": sorted(path(f) for f in files.values() if f["mimeType"] == FOLDER)})
        if p == "/auth":
            code = uuid.uuid4().hex; codes[code] = q
            return self.out(302, headers={"Location": q["redirect_uri"] + "/?" + urlencode({"code": code, "state": q["state"]})})
        if not self.authed(): return
        if self.take("err503"): return self.fail(503, "backendError")
        if self.take("rate"): return self.fail(403, "userRateLimitExceeded")
        if p == "/drive/v3/about": return self.out(200, {"user": {"emailAddress": fault["email"]}, "storageQuota": {"limit": str(5 * 10**12), "usage": str(12 * 10**11)}})
        if p == "/drive/v3/files/generateIds":
            ids = [uuid.uuid4().hex for _ in range(int(q["count"]))]; made.update(ids); return self.out(200, {"ids": ids})
        if p == "/drive/v3/files":
            k = re.fullmatch(r"'([^']+)' in parents and trashed = false and mimeType (!?=) '(.+)'", q["q"])
            if k:   # two to a page, so paging is tried too
                r = sorted((view(f) for f in list(files.values()) if k[1] in f["parents"] and not f["trashed"] and (f["mimeType"] == k[3]) == (k[2] == "=")), key=lambda f: f["name"])
                a = int(q.get("pageToken", 0)); out = {"files": r[a:a+2]}
                if len(r) > a + 2: out["nextPageToken"] = str(a + 2)
                return self.out(200, out)
            m = re.fullmatch(r"name = '((?:\\.|[^'\\])*)' and '([^']+)' in parents and trashed = false and mimeType (!?=) '(.+)'", q["q"])
            if not m: return self.fail(400, "invalidQuery", q["q"])
            name = re.sub(r"\\(.)", r"\1", m[1])
            with lock: r = [view(f) for f in files.values() if f["name"].lower() == name.lower() and m[2] in f["parents"] and not f["trashed"] and (f["mimeType"] == m[4]) == (m[3] == "=")]
            return self.out(200, {"files": r})
        f = files.get(p.rsplit("/", 1)[1])
        if not f: return self.fail(404, "notFound")
        if q.get("alt") != "media": return self.out(200, view(f))
        d = f["data"]; r = re.fullmatch(r"bytes=(\d+)-", self.headers.get("Range") or ""); a = int(r[1]) if r else 0
        if r and a >= len(d): return self.out(416)
        served.append(a)
        head = {"Content-Range": f"bytes {a}-{len(d)-1}/{len(d)}"} if r else {}
        if len(d) - a > 1000 and self.take("cut"):   # half arrives, then the line goes dead
            self.send_response(206 if r else 200)
            for k, v in head.items(): self.send_header(k, v)
            self.send_header("Content-Length", str(len(d) - a)); self.end_headers(); self.wfile.write(d[a:a + (len(d) - a) // 2]); self.wfile.flush(); return self.hang_up()
        self.out(206 if r else 200, d[a:], head)

    def do_POST(self):
        u = urlparse(self.path); q = {k: v[0] for k, v in parse_qs(u.query).items()}
        if "multipart" in u.query and self.take("drop"): self.rfile.read(int(self.headers["Content-Length"]) // 2); return self.hang_up()
        b = self.body()
        if u.path == "/_empty":
            with lock:
                for i in [i for i, f in files.items() if f["trashed"]]: del files[i]
            return self.out(200, {})
        if u.path == "/_fault": fault.update(json.loads(b)); return self.out(200, {})
        if u.path == "/revoke": fault["revoked"] = True; tok[0] += 1; return self.out(200, {})
        if u.path == "/_age":   # as if nothing had been written for a while
            with lock:
                for f in files.values(): f["at"] -= json.loads(b)["seconds"]
            return self.out(200, {})
        if u.path == "/token":
            f = {k: v[0] for k, v in parse_qs(b.decode()).items()}
            if fault["revoked"]: return self.out(400, {"error": "invalid_grant"})
            if f["grant_type"] == "authorization_code":
                c = codes.pop(f["code"])
                import base64
                good = base64.urlsafe_b64encode(hashlib.sha256(f["code_verifier"].encode()).digest()).rstrip(b"=").decode()
                if good != c["code_challenge"] or f["redirect_uri"] != c["redirect_uri"]: return self.out(400, {"error": "invalid_grant"})
            tok[0] += 1
            return self.out(200, {"access_token": f"t{tok[0]}", "refresh_token": "r", "expires_in": 3600, "scope": "https://www.googleapis.com/auth/drive.file" if fault["scope"] else "openid"})
        if not self.authed(): return
        if self.take("err503"): return self.fail(503, "backendError")
        if "multipart" in u.query and self.take("crowd"): return self.fail(403, "userRateLimitExceeded")
        kind = parse_qs(u.query).get("uploadType", [""])[0]; whole = None
        if kind == "multipart":   # name and contents in one request
            if fault["slow"]: time.sleep(fault["slow"])
            edge = re.fullmatch(r"multipart/related; boundary=(\S+)", self.headers["Content-Type"])[1].encode()
            parts = b.split(b"--" + edge); assert len(parts) == 4 and parts[0] == b"" and parts[3] == b"--\r\n", parts
            head, b = parts[1][2:-2].split(b"\r\n\r\n", 1); assert b"application/json" in head
            whole = parts[2][2:-2].split(b"\r\n", 1)[1]; assert len(whole) <= 5_000_000
            with lock: small[0] += 1
        m = json.loads(b)
        if "modifiedTime" in m and not re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)", m["modifiedTime"]):
            return self.fail(400, "invalid", f'Invalid format: "{m["modifiedTime"]}"')   # the real one insists on a time zone
        if m["id"] not in made: return self.fail(400, "invalid", "unknown id")
        if m["id"] in files: return self.fail(409, "fileIdInUse")
        if any(p != "root" and p not in files for p in m["parents"]): return self.fail(404, "notFound", "parent")
        f = dict(id=m["id"], name=m["name"], parents=m["parents"], trashed=False, mimeType=m.get("mimeType", "application/octet-stream"), data=b"", at=time.time())
        if u.path.startswith("/upload"):
            if fault["full"]: return self.fail(403, "storageQuotaExceeded")
            if whole is not None:
                f["data"] = b"\xff" + whole[1:] if self.take("corrupt") else whole
                with lock: files[f["id"]] = f
                if self.take("lose_reply"): return self.hang_up()
                return self.out(200, view(f))
            s = uuid.uuid4().hex; sessions[s] = dict(f=f, size=int(self.headers["X-Upload-Content-Length"]), data=bytearray(), done=False)
            return self.out(200, {}, {"Location": f"http://127.0.0.1:{self.server.server_port}/session/{s}"})
        with lock: files[f["id"]] = f
        self.out(200, view(f))

    def do_PUT(self):
        s = sessions.get(self.path.rsplit("/", 1)[1]); n = int(self.headers.get("Content-Length") or 0); cr = self.headers.get("Content-Range")
        if n and self.take("drop"):   # half arrives, then the line goes dead
            half = self.rfile.read(n // 2)
            if s and not s["done"]: s["data"] += half
            return self.hang_up()
        b = self.body()
        if fault["slow"]: time.sleep(fault["slow"])
        if not self.authed(): return
        if self.take("gone") or not s: return self.fail(404, "notFound")
        if self.take("err503"): return self.fail(503, "backendError")
        if s["done"]: return self.out(200, view(s["f"]))
        if b:
            a, z, t = map(int, re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", cr).groups())
            assert t == s["size"] and z - a + 1 == len(b)
            if a != len(s["data"]): return self.fail(400, "badRange", f"{a} vs {len(s['data'])}")
            if z + 1 != t and len(b) % (256 * 1024): return self.fail(400, "badChunk")
            s["data"] += b
        if len(s["data"]) == s["size"]:
            if self.take("corrupt"): s["data"][0:1] = b"\xff"
            s["done"] = True; s["f"]["data"] = bytes(s["data"])
            with lock: files[s["f"]["id"]] = s["f"]
            if self.take("lose_reply"): return self.hang_up()
            return self.out(200, view(s["f"]))
        self.out(308, headers={"Range": f"bytes=0-{len(s['data'])-1}"} if s["data"] else {})

    def do_PATCH(self):
        u = urlparse(self.path); q = {k: v[0] for k, v in parse_qs(u.query).items()}; b = self.body()
        if not self.authed(): return
        if self.take("err503"): return self.fail(503, "backendError")
        f = files.get(u.path.rsplit("/", 1)[1])
        if not f: return self.fail(404, "notFound")
        with lock:
            if u.path.startswith("/upload"): f["data"] = b; f["at"] = time.time()
            else:
                m = json.loads(b); f["name"] = m.get("name", f["name"]); f["trashed"] = m.get("trashed", f["trashed"])
                if "addParents" in q: f["parents"] = [p for p in f["parents"] if p not in q.get("removeParents", "").split(",")] + [q["addParents"]]
        self.out(200, view(f))

class S(ThreadingHTTPServer): daemon_threads = True; request_queue_size = 64
s = S(("127.0.0.1", int(sys.argv[1]) if len(sys.argv) > 1 else 0), H)
print(s.server_port, flush=True)
s.serve_forever()
