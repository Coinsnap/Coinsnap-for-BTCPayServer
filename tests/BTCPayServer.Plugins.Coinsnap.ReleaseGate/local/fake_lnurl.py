"""Stand-in for the Coinsnap LNURL host on regtest, for the release gate only: LUD-06 pay + Coinsnap's expiry extension + LUD-21
verify, minting on a merchant LND over REST. Standard library only. Usage: fake_lnurl.py HOST LND_URL"""
import base64, hashlib, http.server, json, os, ssl, sys, time, urllib.parse, urllib.request

HOST, LND = sys.argv[1], sys.argv[2].rstrip("/")
MIN_MSAT, MAX_MSAT = 1_000, 200_000_000  # 1 sat .. 200k sat


def lnd(method, path, body=None):
    req = urllib.request.Request(LND + path, method=method,
                                 data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, json.loads(r.read() or b"{}")
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read() or b"{}")


def metadata(user):
    return json.dumps([["text/plain", f"Payment to {user}@{HOST}"], ["text/identifier", f"{user}@{HOST}"]])


class H(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def send(self, obj, status=200):
        b = json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def do_GET(self):
        u = urllib.parse.urlparse(self.path)
        q = urllib.parse.parse_qs(u.query)
        parts = [urllib.parse.unquote(p) for p in u.path.strip("/").split("/")]
        try:
            if parts[:2] == [".well-known", "lnurlp"] and len(parts) == 3:
                user = parts[2]
                return self.send({"tag": "payRequest", "callback": f"https://{HOST}/lnurlp/{urllib.parse.quote(user)}/callback",
                                  "minSendable": MIN_MSAT, "maxSendable": MAX_MSAT, "metadata": metadata(user),
                                  "commentAllowed": 0})
            if parts[0] == "lnurlp" and len(parts) == 3 and parts[2] == "callback":
                user = parts[1]
                amount = int(q["amount"][0])
                if amount < MIN_MSAT or amount > MAX_MSAT or amount % 1000:
                    return self.send({"status": "ERROR", "reason": "Amount out of range"})
                expiry = int(q.get("expiry", ["3600"])[0])
                dh = base64.b64encode(hashlib.sha256(metadata(user).encode()).digest()).decode()
                st, inv = lnd("POST", "/v1/invoices", {"value_msat": str(amount), "expiry": str(expiry), "description_hash": dh})
                if st != 200:
                    return self.send({"status": "ERROR", "reason": f"lnd {st}: {inv}"})
                h = base64.b64decode(inv["r_hash"]).hex()
                return self.send({"pr": inv["payment_request"], "routes": [],
                                  "verify": f"https://{HOST}/lnurlp/{urllib.parse.quote(user)}/verify/{h}"})
            if parts[0] == "lnurlp" and len(parts) == 4 and parts[2] == "verify":
                st, inv = lnd("GET", f"/v1/invoice/{parts[3]}")
                if st != 200:
                    return self.send({"status": "ERROR", "reason": "Not found"})
                settled = inv.get("state") == "SETTLED"
                pre = base64.b64decode(inv["r_preimage"]).hex() if settled else None
                return self.send({"status": "OK", "settled": settled, "preimage": pre, "pr": inv["payment_request"]})
            self.send({"status": "ERROR", "reason": "Not found"}, 404)
        except Exception as e:  # noqa
            self.send({"status": "ERROR", "reason": repr(e)}, 500)

    def log_message(self, fmt, *a):
        print(time.strftime("%H:%M:%S"), self.path, flush=True)


while not (os.path.exists("/certs/leaf.pem") and os.path.exists("/certs/leaf.key")):
    time.sleep(0.5)
srv = http.server.ThreadingHTTPServer(("0.0.0.0", 443), H)
ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
ctx.load_cert_chain("/certs/leaf.pem", "/certs/leaf.key")
srv.socket = ctx.wrap_socket(srv.socket, server_side=True)
print(f"fake LNURL for {HOST} -> {LND}", flush=True)
srv.serve_forever()
