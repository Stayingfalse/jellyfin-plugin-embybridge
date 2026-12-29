"""A stand-in for an Emby server: just what the plugin asks for. Items come from items.json, files from the same folder."""
import json
import os
import re
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

os.chdir(os.path.dirname(os.path.abspath(__file__)))
STREAMS = {"Audio": "Audio", "Movie": "Videos", "Episode": "Videos"}


class Emby(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        with open("requests.log", "a") as log:
            log.write(f"{self.path}\n")

    def send(self, status, body=b"", kind="application/json", headers=()):
        self.send_response(status)
        for name, value in (("Content-Type", kind), ("Content-Length", str(len(body))), *headers):
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(body)

    def json(self, data):
        self.send(200, json.dumps(data).encode())

    def do_GET(self):
        url = urlparse(self.path)
        query = {k.lower(): v[0] for k, v in parse_qs(url.query).items()}
        with open("items.json") as file:
            data = json.load(file)
        items = {x["Id"]: x for x in data["items"]}
        path = url.path.removeprefix("/emby")
        if path == "/System/Info/Public":
            return self.json({"Id": "mock"})
        if self.headers.get("X-Emby-Token") != "token":
            return self.send(401)
        if path == "/Users/u/Views":
            return self.json({"Items": data["views"], "TotalRecordCount": len(data["views"])})
        if path == "/Users/u/Items":
            found = [
                x for x in items.values()
                if x["Type"] in query["includeitemtypes"].split(",")
                and ("parentid" not in query or query["parentid"] in (x["View"], x.get("SeriesId")))
                and ("ids" not in query or x["Id"] in query["ids"].split(","))
                and ("mindatelastsaved" not in query or x.get("Changed"))
            ]
            start, limit = int(query["startindex"]), int(query["limit"])
            asked = query.get("fields", "").split(",")
            page = [{k: v for k, v in x.items() if k not in ("Overview", "Chapters", "Genres") or k in asked} for x in found]
            return self.json({"Items": page[start:start + limit], "TotalRecordCount": len(found)})
        if (m := re.fullmatch(r"/Users/u/Items/(\w+)", path)) and m[1] in items:
            return self.json(items[m[1]])
        if m := re.fullmatch(r"/Items/(\w+)/Images/Primary", path):
            with open("cover.jpg", "rb") as file:
                return self.send(200, file.read(), "image/jpeg")
        m = re.fullmatch(r"/(Audio|Videos)/(\w+)/stream", path)
        if not m or m[2] not in items or STREAMS.get(items[m[2]]["Type"]) != m[1]:
            return self.send(404)
        with open(items[m[2]]["File"], "rb") as file:
            body = file.read()
        kind = "audio/mpeg" if m[1] == "Audio" else "video/mp4"
        if r := re.fullmatch(r"bytes=(\d+)-(\d*)", self.headers.get("Range", "")):
            first, last = int(r[1]), min(int(r[2] or len(body)), len(body) - 1)
            return self.send(206, body[first:last + 1], kind, [("Content-Range", f"bytes {first}-{last}/{len(body)}"), ("Accept-Ranges", "bytes")])
        self.send(200, body, kind, [("Accept-Ranges", "bytes")])


ThreadingHTTPServer(("", 8096), Emby).serve_forever()
