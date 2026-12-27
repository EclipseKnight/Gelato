#!/usr/bin/env python3
"""Gelato scenario runs against a throwaway Jellyfin 12.1.

Each run starts a fresh Jellyfin 12.1 container (its own empty data folder, 127.0.0.1:8099),
installs the Gelato build from this checkout, and points it at a fake Stremio add-on that
serves the fixtures in tests/scenario/fixtures. Every scenario imports, checks the library
(series and episode counts, owners, watch state), imports again, restarts Jellyfin, imports
again, and checks that nothing churned and no new errors were logged. The container and its
data are removed at the end.

Usage: sudo python3 tests/scenario/run.py [--keep] [--only NAME ...] [--port 8099]
Needs Docker and the jellyfin/jellyfin:12.1 image. Never touches another Jellyfin.
"""
import argparse, glob, http.server, json, os, shutil, socket, subprocess, sys, tempfile
import threading, time, traceback, urllib.error, urllib.parse, urllib.request, uuid

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "..", ".."))
FIXTURES = os.path.join(HERE, "fixtures")
IMAGE = "jellyfin/jellyfin:12.1"
GELATO_ID = "94ea4e148163498996fe0a2094bc2d6a"
BRIDGE = "172.17.0.1"  # Docker's default bridge: how the container reaches the fake add-on
AUTH = 'MediaBrowser Client="gelato-scenario", Device="runner", DeviceId="gelato-scenario", Version="1"'

# Scenarios that fail on purpose until the fix named here lands. A known failure doesn't fail
# the run; a known failure that passes is reported so its entry can be removed.
KNOWN = {}


# ---------- fake add-on ----------

class Addon:
    def __init__(self):
        self.stage = None
        self.delay = 0.0
        self.delays = {}  # path prefix -> seconds, on top of delay
        self.requests = []
        self.media = {}  # path -> a video file served for it (with Range), for probes
        addon = self

        class H(http.server.BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_GET(self):
                path = urllib.parse.unquote(urllib.parse.urlparse(self.path).path).lstrip("/")
                addon.requests.append(path)
                if ".." in path.split("/"):
                    return self.send(400, b"{}")
                if path in addon.media:
                    return self.send_media(addon.media[path])
                if addon.delay and path.startswith("stream/"):
                    time.sleep(addon.delay)
                for prefix, secs in list(addon.delays.items()):
                    if path.startswith(prefix):
                        time.sleep(secs)
                # A "skip=N" page is past the end: catalogs here are one page.
                if "/skip=" in path:
                    return self.send(200, b'{"metas":[]}')
                f = os.path.join(addon.stage or "", path.replace(":", "_"))
                if not os.path.isfile(f):
                    shared = os.path.join(FIXTURES, "_shared", path.replace(":", "_"))
                    f = shared if os.path.isfile(shared) else None
                if f is None:
                    return self.send(404, b"{}")
                with open(f, "rb") as fh:
                    self.send(200, fh.read())

            def send(self, code, body):
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def send_media(self, file):
                with open(file, "rb") as fh:
                    body = fh.read()
                start, end = 0, len(body) - 1
                rng = (self.headers.get("Range") or "").removeprefix("bytes=").split("-")
                ranged = len(rng) == 2 and rng[0].isdigit()
                if ranged:
                    start = int(rng[0])
                    end = min(int(rng[1]), end) if rng[1].isdigit() else end
                    if start > end:
                        self.send_response(416)
                        self.send_header("Content-Range", f"bytes */{len(body)}")
                        self.end_headers()
                        return
                self.send_response(206 if ranged else 200)
                self.send_header("Content-Type", "video/mp4" if file.endswith(".mp4") else "video/x-matroska")
                self.send_header("Accept-Ranges", "bytes")
                self.send_header("Content-Length", str(end - start + 1))
                if ranged:
                    self.send_header("Content-Range", f"bytes {start}-{end}/{len(body)}")
                self.end_headers()
                try:
                    self.wfile.write(body[start:end + 1])
                except (BrokenPipeError, ConnectionResetError):
                    pass  # ffprobe stops reading once it has what it needs

        self.server = http.server.ThreadingHTTPServer((BRIDGE, 0), H)
        self.url = f"http://{BRIDGE}:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()


# ---------- Jellyfin ----------

class Jellyfin:
    def __init__(self, port, workdir):
        self.port = port
        self.base = f"http://127.0.0.1:{port}"
        self.name = f"gelato-scenario-{os.getpid()}"
        self.work = workdir
        self.token = None

    def start(self):
        for d in ("config", "cache", "media/movies", "media/series"):
            os.makedirs(os.path.join(self.work, d), exist_ok=True)
        subprocess.run(
            ["docker", "run", "-d", "--name", self.name, "-p", f"127.0.0.1:{self.port}:8096",
             "-v", f"{self.work}/config:/config", "-v", f"{self.work}/cache:/cache",
             "-v", f"{self.work}/media:/gelato", IMAGE],
            check=True, stdout=subprocess.DEVNULL)
        self.wait()

    def wait(self, seconds=120):
        end = time.time() + seconds
        while time.time() < end:
            try:
                info = json.loads(urllib.request.urlopen(self.base + "/System/Info/Public", timeout=2).read())
                if info.get("StartupWizardCompleted") is not None:
                    time.sleep(2)
                    return
            except Exception:
                time.sleep(1)
        raise RuntimeError("Jellyfin didn't start")

    def restart(self):
        subprocess.run(["docker", "restart", self.name], check=True, stdout=subprocess.DEVNULL)
        self.wait()

    def stop(self):
        subprocess.run(["docker", "stop", self.name], check=True, stdout=subprocess.DEVNULL)

    def resume(self):
        subprocess.run(["docker", "start", self.name], check=True, stdout=subprocess.DEVNULL)
        self.wait()
        self.login()

    def sql(self, query):
        """Runs SQL on the stopped server's database (only to set up a scenario)."""
        db = os.path.join(self.work, "config", "data", "jellyfin.db")
        out = subprocess.run(["sqlite3", "-json", db, query], check=True, capture_output=True, text=True).stdout
        return json.loads(out) if out.strip() else []

    def remove(self):
        subprocess.run(["docker", "rm", "-f", self.name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def call(self, method, path, body=None, token=True, raw=False):
        headers = {"Content-Type": "application/json"}
        auth = AUTH + (f', Token="{self.token}"' if token and self.token else "")
        headers["Authorization"] = auth
        data = json.dumps(body).encode() if body is not None else (b"" if method == "POST" else None)
        req = urllib.request.Request(self.base + path, data=data, method=method, headers=headers)
        for attempt in range(30):
            try:
                with urllib.request.urlopen(req, timeout=60) as r:
                    out = r.read()
                break
            except (ConnectionError, urllib.error.URLError) as e:
                # Jellyfin answers 503 or drops connections while it is still starting.
                if isinstance(e, urllib.error.HTTPError) and e.code != 503 or attempt == 29:
                    raise
                time.sleep(2)
        if raw:
            return out
        return json.loads(out) if out else None

    def setup(self, addon_url):
        self.call("POST", "/Startup/Configuration",
                  {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        self.call("GET", "/Startup/User")
        self.call("POST", "/Startup/User", {"Name": "admin", "Password": "scenario"})
        self.call("POST", "/Startup/RemoteAccess", {"EnableRemoteAccess": True})
        self.call("POST", "/Startup/Complete")
        auth = self.call("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "scenario"})
        self.token, self.admin = auth["AccessToken"], auth["User"]["Id"]
        self.viewer = self.call("POST", "/Users/New", {"Name": "viewer", "Password": "scenario"})["Id"]
        for name, ctype, path in (("Movies", "movies", "/gelato/movies"), ("Shows", "tvshows", "/gelato/series")):
            q = urllib.parse.urlencode({"name": name, "collectionType": ctype, "paths": path, "refreshLibrary": "false"})
            self.call("POST", "/Library/VirtualFolders?" + q, {"LibraryOptions": {
                "EnableRealtimeMonitor": False, "EnableInternetProviders": False,
                "TypeOptions": [
                    {"Type": "Series", "MetadataFetchers": ["Gelato"], "ImageFetchers": []},
                    {"Type": "Season", "MetadataFetchers": ["Gelato"], "ImageFetchers": []},
                    {"Type": "Episode", "MetadataFetchers": ["Gelato"], "ImageFetchers": []},
                    {"Type": "Movie", "MetadataFetchers": ["Gelato"], "ImageFetchers": []}]}})
        cfg = self.call("GET", f"/Plugins/{GELATO_ID}/Configuration")
        cfg.update({"Url": addon_url, "MoviePath": "/gelato/movies", "SeriesPath": "/gelato/series",
                    "RemuxDbEnabled": False, "RemuxDbContribute": False, "PreProbe": False,
                    "AnimeMappingUrl": addon_url + "/anime-list-full.json",
                    "KitsuUrl": addon_url + "/kitsu",
                    "Catalogs": [
                        {"Id": "anime", "Type": "series", "Name": "Anime", "Enabled": True, "MaxItems": 100, "Url": ""},
                        {"Id": "films", "Type": "movie", "Name": "Films", "Enabled": True, "MaxItems": 100, "Url": ""}]})
        self.call("POST", f"/Plugins/{GELATO_ID}/Configuration", cfg)
        # The library folders exist once scanned; Gelato finds them on start.
        self.call("POST", "/Library/Refresh")
        self.task("RefreshLibrary")
        self.restart()
        self.login()

    def login(self):
        auth = self.call("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "scenario"}, token=False)
        self.token = auth["AccessToken"]

    def task(self, key, seconds=300):
        t = next(t for t in self.call("GET", "/ScheduledTasks") if t["Key"] == key)
        before = (t.get("LastExecutionResult") or {}).get("EndTimeUtc")
        self.call("POST", f"/ScheduledTasks/Running/{t['Id']}")
        end = time.time() + seconds
        while time.time() < end:
            time.sleep(1)
            t = self.call("GET", f"/ScheduledTasks/{t['Id']}")
            last = t.get("LastExecutionResult") or {}
            if t["State"] == "Idle" and last.get("EndTimeUtc") != before:
                return last.get("Status")
        raise RuntimeError(f"task {key} didn't finish")

    def items(self, kind):
        q = urllib.parse.urlencode({"Recursive": "true", "IncludeItemTypes": kind, "userId": self.admin,
                                    "Fields": "ProviderIds,DateCreated,SeriesId,ParentId,Path"})
        return self.call("GET", "/Items?" + q)["Items"]

    def played(self, user, item_id):
        q = urllib.parse.urlencode({"userId": user})
        return self.call("GET", f"/Items/{item_id}?{q}")["UserData"]["Played"]

    def api_key(self):
        self.call("POST", "/Auth/Keys?app=scenario")
        return next(k["AccessToken"] for k in self.call("GET", "/Auth/Keys")["Items"] if k["AppName"] == "scenario")

    def exists(self, item_id):
        """Asked for without its versions: a page that lists them counts as offering them."""
        return self.get_status(f"/Items/{item_id}/ExternalIdInfos", self.token)[0] == 200

    def forget_offered(self):
        """A restart forgets which versions were offered (and looked up), as half an hour does."""
        self.restart()
        self.login()

    def get_status(self, path, token):
        req = urllib.request.Request(self.base + path, headers={"Authorization": f'MediaBrowser Token="{token}"'})
        try:
            with urllib.request.urlopen(req, timeout=60) as r:
                return r.status, json.loads(r.read() or b"null")
        except urllib.error.HTTPError as e:
            return e.code, None

    def mark_played(self, user, item_id):
        self.call("POST", f"/UserPlayedItems/{item_id}?userId={user}")

    def delete(self, item_id):
        self.call("DELETE", f"/Items/{item_id}")

    def all_log(self):
        lines = []
        for f in sorted(glob.glob(os.path.join(self.work, "config", "log", "*.log"))):
            with open(f, errors="replace") as fh:
                lines += fh.readlines()
        return lines

    def errors(self):
        lines = []
        for f in sorted(glob.glob(os.path.join(self.work, "config", "log", "*.log"))):
            with open(f, errors="replace") as fh:
                lines += [l.rstrip() for l in fh if "[ERR]" in l or "[FTL]" in l]
        return lines


# ---------- scenarios ----------

class Check:
    def __init__(self, name):
        self.name, self.failures = name, []

    def eq(self, what, got, want):
        if got != want:
            self.failures.append(f"{what}: got {got!r}, want {want!r}")

    def true(self, what, ok):
        if not ok:
            self.failures.append(what)


def snapshot(jf):
    series = jf.items("Series")
    episodes = jf.items("Episode")
    movies = jf.items("Movie")
    return {
        "series": sorted((s["Name"], s["DateCreated"]) for s in series),
        "episodes": sorted((e.get("SeriesName"), e.get("ParentIndexNumber"), e.get("IndexNumber"), e.get("SeriesId"), e["DateCreated"]) for e in episodes),
        "movies": sorted((m["Name"], m["DateCreated"]) for m in movies),
    }


def import_all(jf):
    jf.task("GelatoCatalogItemsSync")
    jf.task("SyncSeriesTrees")


def repeat_check(jf, c):
    """Import and sync again, restart, and again: nothing may change and nothing may error."""
    first = snapshot(jf)
    errors = len(jf.errors())
    import_all(jf)
    c.eq("library after a second import", snapshot(jf), first)
    jf.restart(); jf.login()
    import_all(jf)
    c.eq("library after a restart and a third import", snapshot(jf), first)
    new = jf.errors()[errors:]
    c.eq("new errors in the log", new[:5], [])


def by_name(items):
    out = {}
    for i in items:
        out.setdefault(i["Name"], []).append(i)
    return out


def sc_onepiece(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "onepiece", "import1")
    import_all(jf)
    series = jf.items("Series")
    c.eq("series after import 1", len(series), 1)
    eps = jf.items("Episode")
    c.eq("episodes after import 1", len(eps), 3)
    if eps:
        first = min(eps, key=lambda e: e.get("IndexNumber") or 0)
        jf.mark_played(jf.viewer, first["Id"])
    addon.stage = os.path.join(FIXTURES, "onepiece", "import2")
    import_all(jf)
    series = jf.items("Series")
    c.eq("series after the IMDb id changed", len(series), 1)
    if series:
        ids = {k.lower(): v for k, v in series[0].get("ProviderIds", {}).items()}
        c.eq("series takes the new IMDb id", ids.get("imdb"), "tt11737520")
        c.eq("old IMDb id kept as an alias", ids.get("gelatoimdbalias0"), "tt0388629")
    eps = jf.items("Episode")
    c.eq("episodes after the IMDb id changed", len(eps), 3)
    played = [e for e in eps if jf.played(jf.viewer, e["Id"])]
    c.eq("viewer's played episodes kept", len(played), 1)
    repeat_check(jf, c)


def sc_initiald(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "initiald")
    import_all(jf)
    series = jf.items("Series")
    c.eq("stages kept apart", len(series), 5)
    c.eq("episodes", len(jf.items("Episode")), 10)
    for s in series:
        n = len([e for e in jf.items("Episode") if e.get("SeriesId") == s["Id"]])
        c.eq(f"episodes of {s['Name']}", n, 2)
    repeat_check(jf, c)


def sc_sharedtmdb(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "sharedtmdb")
    import_all(jf)
    c.eq("films kept apart", sorted(m["Name"] for m in jf.items("Movie")), ["Film A", "Film B"])
    repeat_check(jf, c)


def sc_comeback(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "comeback", "import1")
    import_all(jf)
    c.eq("episodes while Ended", len(jf.items("Episode")), 3)
    # The show comes back later: a meta fetched under a minute ago counts as fresh, so clear it.
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "comeback", "import2")
    import_all(jf)
    c.eq("series", len(jf.items("Series")), 1)
    c.eq("episodes after it came back", len(jf.items("Episode")), 5)


def sc_sharedepisodes(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "sharedepisodes")
    import_all(jf)
    eps = jf.items("Episode")
    keys = [(e.get("ParentIndexNumber"), e.get("IndexNumber"), e.get("SeriesId")) for e in eps]
    c.eq("no episode listed twice under one series", len(keys), len(set(keys)))
    repeat_check(jf, c)


def sc_blackclover(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "blackclover")
    import_all(jf)
    c.eq("series (season 2 filed under the show)", [s["Name"] for s in jf.items("Series")], ["Black Clover"])
    c.eq("episodes", len(jf.items("Episode")), 5)
    s2 = sorted((e.get("SeriesName"), e.get("ParentIndexNumber"), e.get("IndexNumber")) for e in jf.items("Episode")
                if e.get("ParentIndexNumber") == 2)
    c.eq("season 2 of Black Clover", s2, [("Black Clover", 2, 1), ("Black Clover", 2, 2)])
    repeat_check(jf, c)


def sc_filedgrow(jf, addon, c):
    """A filed season is not copied when the show's own data later lists that season."""
    addon.stage = os.path.join(FIXTURES, "filedgrow", "stage1")
    import_all(jf)
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "filedgrow", "stage2")
    import_all(jf)
    eps = jf.items("Episode")
    s2 = sorted((e.get("ParentIndexNumber"), e.get("IndexNumber")) for e in eps if e.get("ParentIndexNumber") == 2)
    c.eq("season 2 once", s2, [(2, 1), (2, 2)])
    c.eq("episodes", len(eps), 5)
    repeat_check(jf, c)


def sc_splitsafe(jf, addon, c):
    """No parent: its own show. Mapped to season 1: its own show, nothing moved."""
    addon.stage = os.path.join(FIXTURES, "splitsafe")
    import_all(jf)
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["Orphan Season 2", "Partwise", "Partwise Part 2"])
    eps = jf.items("Episode")
    part = sorted((e.get("ParentIndexNumber"), e.get("IndexNumber"), e.get("Path", "").rsplit("/", 1)[-1])
                  for e in eps if e.get("SeriesName") == "Partwise")
    c.eq("Partwise keeps its own episodes", part,
         [(1, 1, "tt0000502:1:1"), (1, 2, "tt0000502:1:2"), (1, 3, "tt0000502:1:3")])
    c.eq("episodes", len(eps), 7)
    repeat_check(jf, c)


def season_files(jf, series, season):
    return sorted((e.get("IndexNumber"), e.get("Path", "").rsplit("/", 1)[-1]) for e in jf.items("Episode")
                  if e.get("SeriesName") == series and e.get("ParentIndexNumber") == season)


def sc_splitfill(jf, addon, c):
    """The show keeps its own season 2; the entry only fills the numbers it lacks, or is left out.
    Then the show lists a new season 2 episode, and two cours of season 3 come in, the second
    numbered on from the first: the season 2 that mixes the show's own and a filed episode takes
    the new one, and both cours are filed."""
    addon.stage = os.path.join(FIXTURES, "splitfill", "stage1")
    import_all(jf)
    c.eq("series (no duplicate season shows)", sorted(s["Name"] for s in jf.items("Series")), ["Fill Show", "Kept Show"])
    c.eq("Fill Show season 2: own 1-2, the entry's 3", season_files(jf, "Fill Show", 2),
         [(1, "tt0000810:2:1"), (2, "tt0000810:2:2"), (3, "mal:80011:3")])
    c.eq("Kept Show season 2: its own only", season_files(jf, "Kept Show", 2),
         [(1, "tt0000820:2:1"), (2, "tt0000820:2:2")])
    c.true("left out logged", any("Kept Show Season 2 (mal:80021) left out" in l for l in jf.all_log()))
    c.eq("episodes", len(jf.items("Episode")), 7)
    # The stage goes live before the restart: the restart clears the meta cache and the
    # startup sync refetches, so the new copy must already be served by the time it runs.
    addon.stage = os.path.join(FIXTURES, "splitfill", "stage2")
    jf.restart(); jf.login()
    import_all(jf)
    c.eq("series after stage 2", sorted(s["Name"] for s in jf.items("Series")), ["Fill Show", "Kept Show"])
    c.eq("Fill Show season 2 gets the show's new 4", season_files(jf, "Fill Show", 2),
         [(1, "tt0000810:2:1"), (2, "tt0000810:2:2"), (3, "mal:80011:3"), (4, "tt0000810:2:4")])
    c.eq("Fill Show season 3: the first cour, then the second filed after it", season_files(jf, "Fill Show", 3),
         [(1, "mal:80012:1"), (2, "mal:80012:2"), (3, "mal:80013:3"), (4, "mal:80013:4")])
    c.eq("Kept Show season 2 after stage 2", season_files(jf, "Kept Show", 2),
         [(1, "tt0000820:2:1"), (2, "tt0000820:2:2")])
    c.eq("episodes after stage 2", len(jf.items("Episode")), 12)
    repeat_check(jf, c)


def sc_splitcours(jf, addon, c):
    """Two cours of one season, listed second part first: the first is filed, the second is its own show."""
    addon.stage = os.path.join(FIXTURES, "splitcours")
    import_all(jf)
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["Cour Show", "Cour Show Season 2 Part 2"])
    c.eq("Cour Show season 2 is the first cour", season_files(jf, "Cour Show", 2),
         [(1, "mal:80031:1"), (2, "mal:80031:2")])
    c.eq("the second cour keeps its episodes", season_files(jf, "Cour Show Season 2 Part 2", 1),
         [(1, "mal:80032:1"), (2, "mal:80032:2")])
    c.eq("episodes", len(jf.items("Episode")), 6)
    repeat_check(jf, c)


def sc_apikey(jf, addon, c):
    """Item read, media segments and delete with an API key and no user id."""
    addon.stage = os.path.join(FIXTURES, "unaired")
    import_all(jf)
    key = jf.api_key()
    eps = {e["Name"]: e for e in jf.items("Episode")}
    series = jf.items("Series")
    if "Aired" not in eps or not series:
        c.true("library imported", False)
        return
    ep = eps["Aired"]["Id"]
    code, _ = jf.get_status(f"/Items?ids={ep}", key)
    c.eq("item read", code, 200)
    code, _ = jf.get_status(f"/MediaSegments/{ep}", key)
    c.eq("media segments", code, 200)
    errors = len(jf.errors())
    req = urllib.request.Request(jf.base + f"/Items/{series[0]['Id']}", method="DELETE",
                                 headers={"Authorization": f'MediaBrowser Token="{key}"'})
    try:
        code = urllib.request.urlopen(req, timeout=60).status
    except urllib.error.HTTPError as e:
        code = e.code
    c.eq("delete", code, 204)
    c.eq("series gone", jf.items("Series"), [])
    c.eq("new errors in the log", jf.errors()[errors:][:5], [])


def sc_delete(jf, addon, c):
    addon.stage = os.path.join(FIXTURES, "delete")
    import_all(jf)
    movies = by_name(jf.items("Movie"))
    c.eq("films imported", sorted(movies), ["Kept Film", "Removed Film"])
    if "Removed Film" not in movies:
        return
    gone = movies["Removed Film"][0]
    jf.mark_played(jf.viewer, gone["Id"])
    jf.mark_played(jf.admin, movies["Kept Film"][0]["Id"])
    jf.delete(gone["Id"])
    c.eq("film gone after the delete", sorted(by_name(jf.items("Movie"))), ["Kept Film"])
    import_all(jf)
    back = by_name(jf.items("Movie")).get("Removed Film", [])
    c.eq("deleted film re-imported", len(back), 1)
    if back:
        c.true("viewer's watch state came back with it", jf.played(jf.viewer, back[0]["Id"]))
        c.true("admin's watch state on the kept film unchanged",
               jf.played(jf.admin, by_name(jf.items("Movie"))["Kept Film"][0]["Id"]))
    repeat_check(jf, c)


def sc_streams(jf, addon, c):
    """Zero streams and a slow add-on don't break an import."""
    addon.stage = os.path.join(FIXTURES, "streams")
    addon.delay = 3.0
    try:
        import_all(jf)
        c.eq("films imported", sorted(m["Name"] for m in jf.items("Movie")), ["No Streams Film", "Slow Film"])
        repeat_check(jf, c)
    finally:
        addon.delay = 0.0


def sc_failedlookup(jf, addon, c):
    """A lookup whose addons all failed is asked again a minute later; a real "none" is remembered."""
    stage = os.path.join(jf.work, "failedlookup-stage")
    shutil.copytree(os.path.join(FIXTURES, "failedlookup"), stage, dirs_exist_ok=True)
    addon.stage = stage
    errors_film, slow_film, empty_film = "tt0000901", "tt0000902", "tt0000903"
    # Errors hidden: the answer is empty, only slow because the addons ran into their timeouts.
    addon.delays[f"stream/movie/{slow_film}"] = 4.0
    try:
        import_all(jf)
        films = {m["ProviderIds"].get("Stremio") or m["ProviderIds"].get("Imdb"): m for m in jf.items("Movie")}
        c.eq("films imported", sorted(films), [errors_film, slow_film, empty_film])
        if len(films) != 3:
            return

        def lookups(film):
            return len([r for r in addon.requests if r.startswith(f"stream/movie/{film}")])

        def play(film):
            info = jf.call("POST", f"/Items/{films[film]['Id']}/PlaybackInfo?userId={jf.admin}", {})
            # Paths are stubbed in the answer; a stream row's source is named after its stream.
            return [ms.get("Name") or "" for ms in info.get("MediaSources") or []]

        before = {f: lookups(f) for f in films}
        for f in films:
            play(f)
        first = {f: lookups(f) - before[f] for f in films}
        c.eq("lookups on the first Play", first, {f: 1 for f in films})
        # A burst of calls right after doesn't ask again, failed or not.
        for f in films:
            play(f)
        c.eq("lookups after a second Play at once", {f: lookups(f) - before[f] for f in films}, first)
        c.true("addon errors logged as a failed lookup",
               any(f'"{errors_film}"' in l and "lookupFailed=True" in l for l in jf.all_log()))
        c.true("slow empty answer logged as a failed lookup",
               any(f'"{slow_film}"' in l and "lookupFailed=True" in l for l in jf.all_log()))
        c.true("quick empty answer logged as a real answer",
               any(f'"{empty_film}"' in l and "streams=0" in l and "lookupFailed=False" in l for l in jf.all_log()))

        # The addons are back: every film has a stream now.
        for f in films:
            shutil.copy(os.path.join(stage, "found.json"), os.path.join(stage, "stream", "movie", f"{f}.json"))
        time.sleep(62)
        sources = {f: play(f) for f in films}
        c.eq("asked again a minute after a failed lookup",
             {f: lookups(f) - before[f] for f in (errors_film, slow_film)}, {errors_film: 2, slow_film: 2})
        for f in (errors_film, slow_film):
            c.true(f"{f} plays the stream found the second time", "Found Stream" in sources[f])
        c.eq("a real empty answer is still remembered", lookups(empty_film) - before[empty_film], 1)
        c.true("the remembered film has no stream yet", "Found Stream" not in sources[empty_film])
        if c.failures:
            print("media sources:", json.dumps(sources)[:1500])
        repeat_check(jf, c)
    finally:
        addon.delays.clear()


def sc_partiallookup(jf, addon, c):
    """Versions a failed lookup (an error entry, or an answer that took 3 s or more) left out stay until a lookup that didn't fail."""
    stage = os.path.join(jf.work, "partiallookup-stage")
    shutil.copytree(os.path.join(FIXTURES, "partiallookup"), stage, dirs_exist_ok=True)
    addon.stage = stage
    film = "tt0000951"
    # Every Play below is due for a lookup again after a few seconds, not an hour.
    set_config(jf, StreamTTL=5, NoStreamsTTL=5)
    import_all(jf)
    movies = jf.items("Movie")
    c.eq("film imported", [m["Name"] for m in movies], ["Partial Answer Film"])
    if len(movies) != 1:
        return
    film_id = movies[0]["Id"]

    def answer(name):
        shutil.copy(os.path.join(stage, "answers", name), os.path.join(stage, "stream", "movie", f"{film}.json"))

    def lookups():
        return len([r for r in addon.requests if r.startswith(f"stream/movie/{film}")])

    def play():
        """Play after the last lookup's mark ran out: the lookup it makes, and the versions after it."""
        time.sleep(6)
        before = lookups()
        jf.call("POST", f"/Items/{film_id}/PlaybackInfo?userId={jf.admin}", {})
        # Read while that lookup's mark holds, so the read only lists the rows there are.
        item = jf.call("GET", f"/Items/{film_id}?userId={jf.admin}")
        return lookups() - before, sorted(ms.get("Name") or "" for ms in item.get("MediaSources") or [])

    c.eq("first Play: one lookup, both versions", play(), (1, ["Stream A", "Stream B"]))
    answer("outage.json")
    c.eq("every add-on timed out: both versions kept", play(), (1, ["Stream A", "Stream B"]))
    answer("partial.json")
    c.eq("add-on B timed out: its version kept", play(), (1, ["Stream A", "Stream B"]))
    c.true("both logged as failed lookups",
           len([l for l in jf.all_log() if f'"{film}"' in l and "lookupFailed=True" in l]) == 2)
    # The same answer without B, no error entries in it: served slowly (3 s or more) it may be
    # partial because an add-on timed out, so B stays; served fast it is complete, so B goes.
    answer("a-only.json")
    addon.delays[f"stream/movie/{film}"] = 4.0
    try:
        c.eq("a slow answer without B and without errors: B's version kept", play(), (1, ["Stream A", "Stream B"]))
    finally:
        addon.delays.clear()
    c.true("the slow answer logged as a failed lookup",
           len([l for l in jf.all_log() if f'"{film}"' in l and "lookupFailed=True" in l]) == 3)
    jf.forget_offered()
    c.eq("a fast full answer without B: B's version goes", play(), (1, ["Stream A"]))
    repeat_check(jf, c)


def sc_reattach(jf, addon, c):
    """The item already has a newer row for a key that also waits on the placeholder."""
    addon.stage = os.path.join(FIXTURES, "reattach")
    import_all(jf)
    film = by_name(jf.items("Movie")).get("Collide Film", [])
    c.eq("film imported", len(film), 1)
    if not film:
        return
    item = film[0]["Id"]
    jf.mark_played(jf.viewer, item)
    jf.delete(item)
    jf.stop()
    uid = jf.viewer.replace("-", "").upper()
    parked = [r for r in jf.sql("SELECT ItemId, UserId, CustomDataKey FROM UserData WHERE RetentionDate IS NOT NULL")
              if r["UserId"].replace("-", "").upper() == uid]
    c.true("viewer's row parked after the delete", len(parked) > 0)
    if not parked:
        jf.resume()
        return
    # Gelato item ids are a hash of path and type, so the re-imported film gets the same id.
    # Give it a newer row (half watched, not played) under the same key before the import.
    item_guid = "-".join([item[:8], item[8:12], item[12:16], item[16:20], item[20:]]).upper()
    keys = sorted({r["CustomDataKey"] for r in parked})
    user_id = parked[0]["UserId"]
    for key in keys:
        jf.sql("INSERT INTO UserData (ItemId, UserId, CustomDataKey, IsFavorite, LastPlayedDate, PlayCount, "
               f"PlaybackPositionTicks, Played) VALUES ('{item_guid}', '{user_id}', '{key}', 1, "
               "'2030-01-01 00:00:00', 1, 6000000000, 0)")
    jf.resume()
    before = sum("Could not reattach" in l for l in jf.all_log())
    import_all(jf)
    back = by_name(jf.items("Movie")).get("Collide Film", [])
    c.eq("film re-imported under the same id", [b["Id"] for b in back], [item])
    c.eq("'Could not reattach' warnings", sum("Could not reattach" in l for l in jf.all_log()) - before, 0)
    jf.stop()
    quoted = ", ".join(f"'{k}'" for k in keys)
    rows = jf.sql(f"SELECT CustomDataKey, PlaybackPositionTicks, IsFavorite FROM UserData WHERE ItemId = '{item_guid}' "
                  f"AND UserId = '{user_id}' AND RetentionDate IS NULL")
    c.eq("viewer's rows on the film keep the newer state",
         sorted((r["CustomDataKey"], r["PlaybackPositionTicks"], r["IsFavorite"]) for r in rows),
         [(k, 6000000000, 1) for k in keys])
    left = jf.sql(f"SELECT CustomDataKey FROM UserData WHERE RetentionDate IS NOT NULL AND CustomDataKey IN ({quoted})")
    c.eq("rows still parked for those keys", len(left), 0)
    jf.resume()


def sc_aliasclash(jf, addon, c):
    """An old IMDb id kept as an alias turns up as another show's id."""
    addon.stage = os.path.join(FIXTURES, "aliasclash", "import1")
    import_all(jf)
    addon.stage = os.path.join(FIXTURES, "aliasclash", "import2")
    import_all(jf)
    # Days later in real life: restart so Gelato's 5-minute meta cache doesn't answer for the old id.
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "aliasclash", "import3")
    import_all(jf)
    series = by_name(jf.items("Series"))
    c.eq("both shows exist", sorted(series), ["Another Show", "One Piece"])
    ids = lambda s: {k.lower(): v for k, v in s.get("ProviderIds", {}).items()}
    if "One Piece" in series:
        op = ids(series["One Piece"][0])
        c.eq("One Piece keeps its own id", op.get("imdb"), "tt11737520")
        c.true("alias removed from One Piece", "tt0388629" not in [v for k, v in op.items() if k.startswith("gelatoimdbalias") and "seen" not in k])
    if "Another Show" in series:
        c.eq("new show has the id", ids(series["Another Show"][0]).get("imdb"), "tt0388629")
        n = len([e for e in jf.items("Episode") if e.get("SeriesId") == series["Another Show"][0]["Id"]])
        c.eq("new show's episodes", n, 2)
    repeat_check(jf, c)


def sc_unaired(jf, addon, c):
    """No stream lookup for an episode that hasn't aired; one due within a day is looked up."""
    import datetime
    stage = os.path.join(jf.work, "unaired-stage")
    shutil.copytree(os.path.join(FIXTURES, "unaired"), stage, dirs_exist_ok=True)
    meta_file = os.path.join(stage, "meta", "series", "tt0000401.json")
    meta = json.load(open(meta_file))
    soon = (datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(hours=12)).strftime("%Y-%m-%dT%H:%M:%S.000Z")
    meta["meta"]["videos"].append({"id": "tt0000401:1:3", "title": "Airs today", "season": 1, "episode": 3, "released": soon})
    json.dump(meta, open(meta_file, "w"))
    shutil.copy(os.path.join(stage, "stream", "series", "tt0000401_1_1.json"),
                os.path.join(stage, "stream", "series", "tt0000401_1_3.json"))
    addon.stage = stage
    import_all(jf)
    eps = {e["Name"]: e for e in jf.items("Episode")}
    c.eq("episodes", sorted(eps), ["Aired", "Airs today", "Not aired"])
    if len(eps) != 3:
        return
    for name in ("Aired", "Airs today", "Not aired"):
        jf.call("POST", f"/Items/{eps[name]['Id']}/PlaybackInfo?userId={jf.admin}", {})
    time.sleep(3)
    asked = [r for r in addon.requests if r.startswith("stream/series/tt0000401")]
    c.true("stream lookup for the aired episode", any(r.startswith("stream/series/tt0000401:1:1") for r in asked))
    c.true("stream lookup for the episode due within a day", any(r.startswith("stream/series/tt0000401:1:3") for r in asked))
    c.eq("stream lookups for the episode that hasn't aired",
         [r for r in asked if r.startswith("stream/series/tt0000401:1:2")], [])


def sc_search(jf, addon, c):
    """A search with an API key and no user id is answered, not HTTP 500."""
    addon.stage = os.path.join(FIXTURES, "unaired")
    import_all(jf)
    key = jf.api_key()
    q = urllib.parse.urlencode({"searchTerm": "Lumen", "Recursive": "true", "IncludeItemTypes": "Movie,Series", "Limit": 20})
    code, body = jf.get_status("/Items?" + q, key)
    c.eq("API-key search without a user id", code, 200)
    names = sorted(i["Name"] for i in (body or {}).get("Items", []))
    c.eq("results", names, ["Lumen", "Lumen Film"])
    q = urllib.parse.urlencode({"searchTerm": "Lumen", "Recursive": "true", "IncludeItemTypes": "Movie,Series",
                                "Limit": 20, "userId": jf.admin})
    code, body = jf.get_status("/Items?" + q, jf.token)
    c.eq("user search", code, 200)
    c.eq("user results", sorted(i["Name"] for i in (body or {}).get("Items", [])), ["Lumen", "Lumen Film"])


def ids_of(jf, name):
    return next((s.get("ProviderIds", {}) for s in jf.items("Series") if s["Name"] == name), {})


def sc_cinemeta(jf, addon, c):
    """A show from a catalogue without native ids, later listed by a kitsu catalogue: one show."""
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage1")
    import_all(jf)
    first = jf.items("Series")
    c.eq("series after the first import", [s["Name"] for s in first], ["Cine Show"])
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage2")
    import_all(jf)
    series = jf.items("Series")
    c.eq("series after the kitsu import", [(s["Name"], s["Id"]) for s in series], [(s["Name"], s["Id"]) for s in first])
    c.eq("native id stored", {k.lower(): v for k, v in ids_of(jf, "Cine Show").items()}.get("kitsu"), "601")
    c.eq("episodes", len(jf.items("Episode")), 3)
    repeat_check(jf, c)


def sc_imdbclaim(jf, addon, c):
    """An OVA with the IMDb id of a show known by that id only doesn't take it; season 1 does."""
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage1")
    import_all(jf)
    first = jf.items("Series")
    addon.stage = os.path.join(FIXTURES, "imdbclaim")
    import_all(jf)
    c.eq("series after the OVA", sorted(s["Name"] for s in jf.items("Series")), ["Cine Show", "Cine Show OVA"])
    c.eq("Cine Show not taken by the OVA", {k.lower(): v for k, v in ids_of(jf, "Cine Show").items()}.get("kitsu"), None)
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage2")
    import_all(jf)
    series = jf.items("Series")
    c.eq("series after season 1", sorted(s["Name"] for s in series), ["Cine Show", "Cine Show OVA"])
    c.eq("season 1 found the show", [s["Id"] for s in series if s["Name"] == "Cine Show"], [s["Id"] for s in first])
    c.eq("native id stored", {k.lower(): v for k, v in ids_of(jf, "Cine Show").items()}.get("kitsu"), "601")
    c.eq("episodes", len(jf.items("Episode")), 4)
    repeat_check(jf, c)


def sc_imdbshared(jf, addon, c):
    """The IMDb-only show and the OVA that shares its IMDb id keep their own episodes."""
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage1")
    import_all(jf)
    addon.stage = os.path.join(FIXTURES, "imdbclaim")
    import_all(jf)
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "cinemeta", "stage1")
    import_all(jf)

    def files():
        return sorted((e.get("SeriesName"), e.get("Path", "").rsplit("/", 1)[-1]) for e in jf.items("Episode"))
    want = [("Cine Show", "tt0000601:1:1"), ("Cine Show", "tt0000601:1:2"), ("Cine Show", "tt0000601:1:3"),
            ("Cine Show OVA", "kitsu:603:1")]
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["Cine Show", "Cine Show OVA"])
    # The IMDb-only import finds the show, never the OVA (see CatalogIdentity.PickForIdsOnly).
    c.eq("Cine Show still without a native id", {k.lower(): v for k, v in ids_of(jf, "Cine Show").items()}.get("kitsu"), None)
    c.eq("OVA keeps its native id", {k.lower(): v for k, v in ids_of(jf, "Cine Show OVA").items()}.get("kitsu"), "603")
    c.eq("episodes after the IMDb-only import", files(), want)
    jf.task("SyncSeriesTrees")
    c.eq("episodes after a tree sync", files(), want)
    repeat_check(jf, c)


def sc_rekeyguard(jf, addon, c):
    """An IMDb id another show already has is not taken over."""
    addon.stage = os.path.join(FIXTURES, "rekeyguard", "stage1")
    import_all(jf)
    jf.restart(); jf.login()
    addon.stage = os.path.join(FIXTURES, "rekeyguard", "stage2")
    import_all(jf)
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["Show A", "Show B"])
    c.eq("Show A keeps its IMDb id", ids_of(jf, "Show A").get("Imdb"), "tt0000701")
    c.eq("Show B keeps its IMDb id", ids_of(jf, "Show B").get("Imdb"), "tt0000702")
    c.true("logged", any("already has; kept" in l for l in jf.all_log()))
def set_config(jf, **values):
    cfg = jf.call("GET", f"/Plugins/{GELATO_ID}/Configuration")
    cfg.update(values)
    jf.call("POST", f"/Plugins/{GELATO_ID}/Configuration", cfg)


def sc_dupreport(jf, addon, c):
    """The report lists a series whose episodes all belong to another one; nothing is changed."""
    # The copy arrives at a later import, as the One Piece copy did.
    addon.stage = os.path.join(FIXTURES, "dupreport", "stage1")
    import_all(jf)
    addon.stage = os.path.join(FIXTURES, "dupreport", "stage2")
    import_all(jf)
    before = snapshot(jf)
    c.eq("task", jf.task("GelatoDuplicatesReport"), "Completed")
    report = jf.call("GET", "/gelato/duplicates") or {}
    likely = [f for f in report.get("findings", []) if f.get("confidence") == 0 or f.get("Confidence") == 0]
    names = [sorted(i.get("name") or i.get("Name") for i in (f.get("items") or f.get("Items"))) for f in likely]
    c.eq("likely duplicates", names, [["One Piece", "One Piece (copy)"]])
    if names != [["One Piece", "One Piece (copy)"]]:
        print("report:", json.dumps(report)[:1500])
        print("conflict log:", [l.strip()[:200] for l in jf.all_log() if "belong to another" in l])
    reason = (likely[0].get("reason") or likely[0].get("Reason") or "") if likely else ""
    c.true("reason says the same show", "the same show" in reason)
    c.eq("library unchanged by the report", snapshot(jf), before)
    page = jf.call("GET", "/web/ConfigurationPage?name=config", raw=True) or b""
    page = page.decode() if isinstance(page, bytes) else str(page)
    c.true("config page has the Possible duplicates section", 'id="gelatoDuplicates"' in page and "GelatoDuplicatesReport" in page)


def sc_exclude(jf, addon, c):
    """A title on the exclude list is not created, by catalog id or by IMDb id; others are."""
    set_config(jf, ExcludedIds=["kitsu:13 # the copy"])
    addon.stage = os.path.join(FIXTURES, "sharedepisodes")
    import_all(jf)
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["One Piece"])
    c.eq("episodes", len(jf.items("Episode")), 3)
    set_config(jf, ExcludedIds=["tt0000301"])
    addon.stage = os.path.join(FIXTURES, "streams")
    import_all(jf)
    c.eq("films", sorted(m["Name"] for m in jf.items("Movie")), ["Slow Film"])
    set_config(jf, ExcludedIds=[])
    import_all(jf)
    c.eq("films after the list is cleared", sorted(m["Name"] for m in jf.items("Movie")), ["No Streams Film", "Slow Film"])


def sc_searchexclude(jf, addon, c):
    """A title on the exclude list is left out of the search, where the add-on's search answer has
    it; a "series:" entry leaves out the series only, not a film with the same IMDb id."""
    set_config(jf, ExcludedIds=["tt0000501 # empty copy", "series:tt0000504 # the series, not the film"])
    addon.stage = os.path.join(FIXTURES, "searchexclude")
    import_all(jf)
    c.eq("series", sorted(s["Name"] for s in jf.items("Series")), ["Drift"])
    c.eq("films", sorted(m["Name"] for m in jf.items("Movie")), ["Drift Film", "Pass Film"])

    def search(term):
        q = urllib.parse.urlencode({"searchTerm": term, "Recursive": "true", "IncludeItemTypes": "Movie,Series",
                                    "Limit": 20, "userId": jf.admin})
        code, body = jf.get_status("/Items?" + q, jf.token)
        c.eq(f"search {term}", code, 200)
        return [i["Name"] for i in (body or {}).get("Items", [])]
    # In the add-on's order (its film catalog first): the real show comes before a show the library
    # doesn't have, which is still found (a temporary result); the excluded copy that came first is gone.
    c.eq("search Drift", search("Drift"), ["Drift Film", "Drift", "Drift Again"])
    c.eq("search Pass", search("Pass"), ["Pass Film"])
    repeat_check(jf, c)


def sc_unknownname(jf, addon, c):
    """An entry with no IMDb, TMDB or TVDB id named "Unknown" takes its Kitsu title and is locked, so no
    provider looks it up by that name; a real name stays as it is; without a Kitsu answer it keeps the
    catalogue's data and is still locked."""
    addon.stage = os.path.join(FIXTURES, "unknownname")
    import_all(jf)

    def state(kind):
        out = []
        for i in jf.items(kind):
            full = jf.call("GET", f"/Items/{i['Id']}?userId={jf.admin}")
            out.append((full["Name"], full.get("LockData", False), "Primary" in (full.get("ImageTags") or {})))
        return sorted(out)
    # (name, locked, has the catalogue's poster)
    c.eq("series", state("Series"), [("Kitsu Show Title", True, True), ("Real Donghua", False, True), ("Unknown", True, True)])
    c.eq("films", state("Movie"), [("Kitsu Film Title", True, True)])
    c.eq("episodes", sorted((e.get("SeriesName"), e["Name"]) for e in jf.items("Episode")),
         [("Kitsu Show Title", "Episode 1"), ("Kitsu Show Title", "Episode 2"),
          ("Real Donghua", "Episode 1"), ("Real Donghua", "Episode 2"), ("Unknown", "Episode 1")])
    c.true("Kitsu asked for the placeholder entries only",
           sorted({r for r in addon.requests if r.startswith("kitsu/")}) == ["kitsu/anime/91011", "kitsu/anime/91013", "kitsu/anime/91014"])
    repeat_check(jf, c)


def sc_placeholderprobe(jf, addon, c):
    """A probe of a debrid proxy's placeholder clip is not cached; one already cached is dropped when read."""
    stage = os.path.join(jf.work, "placeholderprobe-stage")
    shutil.copytree(os.path.join(FIXTURES, "placeholderprobe"), stage, dirs_exist_ok=True)
    addon.stage = stage
    first, cached = "tt0000961", "tt0000962"
    hashes = {first: "61" * 20, cached: "62" * 20}
    # What a proxy answers for a file that isn't ready: 30 s of a still 720p picture, no audio.
    placeholder = os.path.join(stage, "placeholder.mp4")
    real = os.path.join(stage, "film.mkv")
    # Made with the ffmpeg the Jellyfin image ships, so the machine running this needs none.
    ff = ["docker", "run", "--rm", "-v", f"{stage}:/out", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg",
          IMAGE, "-v", "error", "-y"]
    subprocess.run(ff + ["-f", "lavfi", "-i", "color=c=black:s=1280x720:r=1", "-t", "30",
                         "-c:v", "libx264", "-tune", "stillimage", "-pix_fmt", "yuv420p",
                         "-movflags", "+faststart", "/out/placeholder.mp4"], check=True)
    # The film: 10 minutes (its runtime in the meta) with sound.
    subprocess.run(ff + ["-f", "lavfi", "-i", "testsrc=s=160x90:r=5", "-f", "lavfi",
                         "-i", "sine=f=440:sample_rate=48000", "-t", "600", "-c:v", "libx264",
                         "-preset", "ultrafast", "-c:a", "aac", "-b:a", "32k", "/out/film.mkv"], check=True)
    size = os.path.getsize(real)
    for film, h in hashes.items():
        name = f"Placeholder.Film.{film}.2020.1080p.BluRay.FLAC.x264.mkv"
        with open(os.path.join(stage, "stream", "movie", f"{film}.json"), "w") as fh:
            json.dump({"streams": [{
                "name": "Probe Stream", "title": name, "url": f"{addon.url}/media/{film}.mkv",
                "behaviorHints": {"filename": name, "videoSize": size},
                "streamData": {"torrent": {"infoHash": h, "fileIdx": 0}, "size": size, "filename": name}}]}, fh)
    cache_file = os.path.join(jf.work, "config", "data", "gelato", "media-info-cache.json")

    def cache():
        if not os.path.isfile(cache_file):
            return {}
        with open(cache_file) as fh:
            return json.load(fh)

    def described(entry):
        """Runtime in seconds and whether it has audio (MediaStreamType.Audio is 0)."""
        return round(entry["RunTimeTicks"] / 1e7), any(s.get("Type") == 0 for s in entry["Streams"])

    set_config(jf, StreamTTL=5)
    import_all(jf)
    films = {m["ProviderIds"].get("Stremio") or m["ProviderIds"].get("Imdb"): m for m in jf.items("Movie")}
    c.eq("films imported", sorted(films), [first, cached])
    if len(films) != 2:
        return

    def source(info):
        src = (info.get("MediaSources") or [{}])[0]
        return (round((src.get("RunTimeTicks") or 0) / 1e7),
                any(s.get("Type") == "Audio" for s in src.get("MediaStreams") or []),
                src.get("Container"))

    def details(film):
        time.sleep(6)  # past StreamTTL: the read syncs the streams again
        return source(jf.call("GET", f"/Items/{films[film]['Id']}?userId={jf.admin}"))

    def play(film):
        """Play after the stream rows' TTL. A source with no media streams is not probed yet (the
        sync or the probe is still running, as it can be on a loaded machine, and the runtime is
        still the meta's): ask again until it has some."""
        time.sleep(6)
        end = time.time() + 120
        while True:
            try:
                info = jf.call("POST", f"/Items/{films[film]['Id']}/PlaybackInfo?userId={jf.admin}", {})
            except TimeoutError:  # the probe itself can outlast one request on a loaded machine
                info = {}
                if time.time() > end:
                    raise
            if (info.get("MediaSources") or [{}])[0].get("MediaStreams") or time.time() > end:
                return source(info)
            time.sleep(2)

    clip = (30, False, "mov,mp4,m4a,3gp,3g2,mj2")
    whole = (600, True, "mkv")

    # An entry an older build cached for the second film, whose meta gives no runtime: the
    # placeholder's details, keyed to the real file.
    jf.stop()
    os.makedirs(os.path.dirname(cache_file), exist_ok=True)
    seeded = cache()
    seeded[f"{hashes[cached]}:0"] = {
        "RunTimeTicks": 300_000_000, "Container": clip[2], "Size": None,
        "TotalBitrate": 4908, "Width": 1280, "Height": 720, "DefaultVideoStreamIndex": 0,
        "HasSubtitles": False, "Streams": [{"Type": 1, "Index": 0, "Codec": "h264", "Width": 1280, "Height": 720}],
        "LastUsedUtc": "2026-12-15T00:00:00Z"}
    with open(cache_file, "w") as fh:
        json.dump(seeded, fh)
    jf.resume()
    addon.media = {f"media/{first}.mkv": placeholder, f"media/{cached}.mkv": real}

    shown = details(cached)[:2]  # runtime and audio; the details shorten the container
    c.true(f"the details don't offer the cached placeholder clip (got {shown})", shown != clip[:2])
    c.true("the cached placeholder dropped when read",
           any("Dropped the media-info cache entry" in l and hashes[cached] in l for l in jf.all_log()))
    c.eq("Play probes the real file", play(cached), whole)

    # The first probe of the other film gets the placeholder. What plays is the clip, as before,
    # but the cache doesn't keep it (checked after a restart, which writes what the cache holds),
    # and the next Play probes the file again.
    c.eq("the first probe gets the placeholder", play(first), clip)
    c.true("the placeholder probe logged as not fitting", any("doesn't fit its file" in l for l in jf.all_log()))
    jf.restart(); jf.login()
    c.true("the placeholder not cached", f"{hashes[first]}:0" not in cache())
    addon.media[f"media/{first}.mkv"] = real
    c.eq("the next Play probes the real file", play(first), whole)

    jf.restart(); jf.login()
    c.eq("the cache holds the real file for both films",
         {k: described(v) for k, v in cache().items()},
         {f"{hashes[first]}:0": (600, True), f"{hashes[cached]}:0": (600, True)})
    repeat_check(jf, c)


def sc_purgeplaying(jf, addon, c):
    """The stream purge and a new lookup keep every version of a film a session is playing (paused counts), and remove them once it stopped."""
    stage = os.path.join(jf.work, "purgeplaying-stage")
    shutil.copytree(os.path.join(FIXTURES, "purgeplaying"), stage, dirs_exist_ok=True)
    addon.stage = stage
    import_all(jf)
    films = {m["Name"]: m["Id"] for m in jf.items("Movie")}
    c.eq("films imported", sorted(films), ["Idle Film", "Played Film"])
    if len(films) != 2:
        return

    def versions(film, user=None):
        """Play syncs the streams; the details list them. The first one is listed with the film's own id."""
        user = user or jf.admin
        jf.call("POST", f"/Items/{films[film]}/PlaybackInfo?userId={user}", {})
        item = jf.call("GET", f"/Items/{films[film]}?userId={user}")
        return {ms.get("Name"): ms["Id"] for ms in item.get("MediaSources") or []}

    def left(rows):
        """The versions still in the library, of those with an id of their own."""
        return [n for n in ("Stream B", "Stream C") if jf.exists(rows[n])]

    def lookups():
        return len([r for r in addon.requests if r.startswith("stream/movie/tt0000971")])

    def forget_lookups():
        """The next visit looks the streams up again: saving the settings clears what is remembered."""
        set_config(jf)

    def pick(version):
        info = jf.call("POST", f"/Items/{films['Played Film']}/PlaybackInfo?userId={jf.admin}",
                       {"MediaSourceId": played[version]})
        return [ms["Id"] for ms in info.get("MediaSources") or []]

    def report(what, version, **extra):
        jf.call("POST", f"/Sessions/Playing{what}", {
            "ItemId": films["Played Film"], "MediaSourceId": played[version], "PlayMethod": "DirectPlay",
            "CanSeek": True, "PositionTicks": 600_000_000, **extra})

    def purge():
        c.eq("purge task", jf.task("PurgeGelatoStreamsTask"), "Completed")

    names, own = ["Stream A", "Stream B", "Stream C"], ["Stream B", "Stream C"]
    played, idle = versions("Played Film"), versions("Idle Film")
    c.eq("versions before the purge", (sorted(played), sorted(idle)), (names, names))
    c.eq("another user's versions", sorted(versions("Played Film", jf.viewer)), names)
    if c.failures:
        return
    c.eq("each version found by its id", (left(played), left(idle)), (own, own))
    c.eq("the first version has the film's id", played["Stream A"], films["Played Film"])

    # The first version plays: the session names the film only.
    def pause_first():
        report("", "Stream A")
        report("/Progress", "Stream A", IsPaused=True)

    # Without what was just offered, so only the session keeps the versions.
    jf.forget_offered()
    pause_first()
    purge()
    c.eq("the paused film keeps its versions", left(played), own)
    c.eq("the other film's versions are gone", left(idle), [])
    c.eq("the paused film's versions looked up again", versions("Played Film"), played)
    purge()
    before = lookups()
    c.eq("the paused film's versions after the purge", versions("Played Film"), played)
    c.eq("the purge didn't forget the paused film's lookup", lookups() - before, 0)

    # The add-on lists the same versions in another order: the film's id stays with the one played.
    shutil.copy(os.path.join(stage, "answers", "reordered.json"), os.path.join(stage, "stream", "movie", "tt0000971.json"))
    forget_lookups()
    before = lookups()
    c.eq("a new order moves no version of the paused film", versions("Played Film"), played)
    c.eq("another user's lookup doesn't either", (versions("Played Film", jf.viewer), versions("Played Film")), (played, played))
    c.eq("both users' visits got the new order", lookups() - before, 2)
    c.eq("a version picked by hand is found by its own id", pick("Stream B"), [played["Stream B"]])

    # The add-on now lists B and a new D. Another user opens the film, then the same user does on a
    # second device.
    shutil.copy(os.path.join(stage, "answers", "b-and-d.json"), os.path.join(stage, "stream", "movie", "tt0000971.json"))
    jf.forget_offered()
    pause_first()
    before = lookups()
    c.eq("another user gets the listed versions only", sorted(versions("Played Film", jf.viewer)), ["Stream B", "Stream D"])
    c.eq("their lookup keeps the versions of the paused film", left(played), own)
    now = versions("Played Film")
    c.eq("the player keeps every version and gets the new one", sorted(now), names + ["Stream D"])
    c.eq("both users' visits looked the streams up", lookups() - before, 2)
    c.eq("the version played still has the film's id", now.get("Stream A"), films["Played Film"])

    # Switching to a version that is no longer listed and wasn't played before.
    c.eq("another version can be picked", pick("Stream C"), [played["Stream C"]])
    report("/Progress", "Stream C")
    purge()
    c.eq("the film keeps its versions after the switch", left(played), own)

    report("/Stopped", "Stream C")
    jf.forget_offered()
    now = versions("Played Film")
    c.eq("the next lookup after playback leaves the listed versions", sorted(now), ["Stream B", "Stream D"])
    c.eq("the first one listed now has the film's id", now.get("Stream B"), films["Played Film"])
    c.eq("the version no longer listed is gone", left(played), ["Stream B"])
    jf.forget_offered()
    purge()
    c.eq("the versions go once playback stopped", left(played), [])
    repeat_check(jf, c)


def sc_offered(jf, addon, c):
    """A version on a page someone has open still plays when the refresh that page started no longer lists it."""
    stage = os.path.join(jf.work, "offered-stage")
    shutil.copytree(os.path.join(FIXTURES, "purgeplaying"), stage, dirs_exist_ok=True)
    addon.stage = stage
    # 150 s with sound and a subtitle, made with the ffmpeg the Jellyfin image ships.
    with open(os.path.join(stage, "film.srt"), "w") as fh:
        fh.write("1\n00:00:01,000 --> 00:00:05,000\nHello\n")
    subprocess.run(["docker", "run", "--rm", "-v", f"{stage}:/out", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg",
                    IMAGE, "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc=s=160x90:r=5",
                    "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000", "-i", "/out/film.srt",
                    "-map", "0:v", "-map", "1:a", "-map", "2:s", "-t", "150", "-c:v", "libx264", "-preset", "ultrafast",
                    "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "32k", "-c:s", "srt", "/out/film.mkv"], check=True)
    addon.media = {f"media/{n}.mkv": os.path.join(stage, "film.mkv") for n in "ABCD"}

    def lists(names):
        with open(os.path.join(stage, "stream", "movie", "tt0000971.json"), "w") as fh:
            json.dump({"streams": [{"name": f"Stream {n}", "url": f"{addon.url}/media/{n}.mkv"} for n in names]}, fh)

    lists("ABC")
    set_config(jf, StreamTTL=5)
    import_all(jf)
    film = next(m["Id"] for m in jf.items("Movie") if m["Name"] == "Played Film")

    def page(user=None):
        """The versions the film's page lists, in order: (name, id)."""
        item = jf.call("GET", f"/Items/{film}?userId={user or jf.admin}")
        return [(ms.get("Name"), ms["Id"]) for ms in item.get("MediaSources") or []]

    def play(source):
        info = jf.call("POST", f"/Items/{film}/PlaybackInfo?userId={jf.admin}", {"MediaSourceId": source})
        return [(ms.get("Name"), ms["Id"], len(ms.get("MediaStreams") or [])) for ms in info.get("MediaSources") or []]

    def status(path):
        try:
            jf.call("GET", path, raw=True)
            return 200
        except urllib.error.HTTPError as e:
            return e.code

    def lookups_done():
        return len([l for l in jf.all_log() if "SyncStreams finished" in l and "tt0000971" in l])

    def refreshed(before):
        end = time.time() + 60
        while lookups_done() == before and time.time() < end:
            time.sleep(0.5)
        c.eq("one refresh ran behind the page", lookups_done() - before, 1)

    offered = page()
    ids = dict(offered)
    c.eq("the page lists the versions", [n for n, _ in offered], ["Stream A", "Stream B", "Stream C"])
    if c.failures:
        return
    c.eq("the first one has the film's id", ids["Stream A"], film)
    c.eq("the first and the last one probed", (play(film), play(ids["Stream C"])),
         ([("Stream A", film, 3)], [("Stream C", ids["Stream C"], 3)]))
    # What was offered so far doesn't count.
    jf.forget_offered()

    # The page opened later: its versions are answered at once, and the refresh behind it gets
    # another list before anyone presses Play.
    lists("DB")
    before = lookups_done()
    c.eq("the page is answered with the versions known", page(), offered)
    refreshed(before)

    # What a player asks for.
    row = ids["Stream C"]
    c.eq("the playlist of a version no longer listed",
         status(f"/Videos/{film}/master.m3u8?mediaSourceId={row}&playSessionId=offered&videoCodec=h264&audioCodec=aac"), 200)
    c.eq("its subtitles", status(f"/Videos/{film}/{row}/Subtitles/2/0/Stream.vtt"), 200)
    c.eq("its playback info", play(row), [("Stream C", row, 3)])
    c.eq("the film's id plays the version it was offered for", play(film), [("Stream A", film, 3)])
    c.eq("the page: that one first, then the listed ones, then the one kept",
         [n for n, _ in page()], ["Stream A", "Stream D", "Stream B", "Stream C"])
    c.eq("another user gets the listed ones only", [n for n, _ in page(jf.viewer)], ["Stream D", "Stream B"])
    c.eq("purge task", jf.task("PurgeGelatoStreamsTask"), "Completed")
    c.eq("the purge keeps them", jf.exists(row), True)

    # Offered no longer: the next lookup takes them.
    jf.forget_offered()
    play(ids["Stream B"])
    c.eq("then the next lookup leaves the listed ones", [n for n, _ in page()], ["Stream D", "Stream B"])
    c.eq("the first one listed has the film's id", page()[0][1], film)
    c.eq("the one kept is gone", jf.exists(row), False)

    # The add-on lists the same versions in another order: the first one is still listed, but no
    # longer first. Whatever a player sends along, it gets the version playback info described.
    lists("BD")
    time.sleep(6)  # StreamTTL
    before = lookups_done()
    first = page()
    c.eq("the page before the new order", [n for n, _ in first], ["Stream D", "Stream B"])
    refreshed(before)

    def start(user):
        """Playback info for the film's id: the version it describes, and the play session."""
        info = jf.call("POST", f"/Items/{film}/PlaybackInfo?userId={user}", {"MediaSourceId": film})
        return [ms.get("Name") for ms in info["MediaSources"]], info["PlaySessionId"]

    def fetched(path, **headers):
        """The version whose file the server fetches to answer the request."""
        seen = len(addon.requests)
        with urllib.request.urlopen(urllib.request.Request(jf.base + path, headers=headers), timeout=60) as r:
            r.read()
        return sorted({f"Stream {r[6]}" for r in addon.requests[seen:] if r.startswith("media/")})

    stream = f"/Videos/{film}/stream?static=true&mediaSourceId={film}"
    segment = (f"/Videos/{film}/hls1/main/0.ts?mediaSourceId={film}&deviceId=offered&videoCodec=h264&audioCodec=aac"
               "&segmentContainer=ts&segmentLength=6&runtimeTicks=0&actualSegmentLengthTicks=60000000")
    key = jf.api_key()
    described, session = start(jf.admin)
    c.eq("playback info for the film's id", described, ["Stream D"])
    c.eq("a stream without a token", fetched(stream), described)
    c.eq("a stream with the token in the header",
         fetched(stream, Authorization=f'MediaBrowser Token="{jf.token}"'), described)
    c.eq("a stream with the token in the query", fetched(f"{stream}&ApiKey={jf.token}"), described)
    c.eq("subtitles without a token", fetched(f"/Videos/{film}/{film}/Subtitles/2/0/Stream.vtt"), described)
    c.eq("a segment with an API key, which names no user",
         fetched(f"{segment}&playSessionId=apikey&ApiKey={key}"), described)

    # Another user is offered the new order: the play session says whose request it is.
    page(jf.viewer)
    theirs, their_session = start(jf.viewer)
    c.eq("another user's playback info", theirs, ["Stream B"])
    c.eq("a stream without a token, by the first user's play session",
         fetched(f"{stream}&playSessionId={session}"), described)
    c.eq("a stream without a token, by the other user's play session",
         fetched(f"{stream}&playSessionId={their_session}"), theirs)
    c.eq("a stream that names nobody gets the add-on's first version", fetched(stream), ["Stream B"])
    repeat_check(jf, c)


SCENARIOS = {
    "initiald": sc_initiald,
    "sharedtmdb": sc_sharedtmdb,
    "delete": sc_delete,
    "streams": sc_streams,
    "failedlookup": sc_failedlookup,
    "partiallookup": sc_partiallookup,
    "onepiece": sc_onepiece,
    "sharedepisodes": sc_sharedepisodes,
    "comeback": sc_comeback,
    "blackclover": sc_blackclover,
    "reattach": sc_reattach,
    "aliasclash": sc_aliasclash,
    "unaired": sc_unaired,
    "search": sc_search,
    "cinemeta": sc_cinemeta,
    "imdbclaim": sc_imdbclaim,
    "imdbshared": sc_imdbshared,
    "rekeyguard": sc_rekeyguard,
    "splitsafe": sc_splitsafe,
    "splitfill": sc_splitfill,
    "splitcours": sc_splitcours,
    "filedgrow": sc_filedgrow,
    "apikey": sc_apikey,
    "dupreport": sc_dupreport,
    "exclude": sc_exclude,
    "searchexclude": sc_searchexclude,
    "unknownname": sc_unknownname,
    "placeholderprobe": sc_placeholderprobe,
    "purgeplaying": sc_purgeplaying,
    "offered": sc_offered,
}


def build():
    out = os.path.join(REPO, "bin", "scenario")
    subprocess.run(["dotnet", "build", os.path.join(REPO, "Gelato.csproj"), "-c", "Release", "-o", out, "--nologo", "-v", "q"],
                   check=True, stdout=subprocess.DEVNULL)
    return out


def port_free(port):
    with socket.socket() as s:
        return s.connect_ex(("127.0.0.1", port)) != 0


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8099)
    ap.add_argument("--only", nargs="*")
    ap.add_argument("--keep", action="store_true", help="keep the data folder of the last scenario")
    a = ap.parse_args()
    if not port_free(a.port):
        sys.exit(f"Port {a.port} is in use; wait for it to be free.")
    dll_dir = build()
    addon = Addon()
    results = {}
    for name in a.only or SCENARIOS:
        work = tempfile.mkdtemp(prefix=f"gelato-scenario-{name}-")
        jf = Jellyfin(a.port, work)
        c = Check(name)
        t0 = time.time()
        try:
            plugin_dir = os.path.join(work, "config", "plugins", "Gelato_scenario")
            os.makedirs(plugin_dir)
            for f in glob.glob(os.path.join(dll_dir, "*.dll")):
                shutil.copy(f, plugin_dir)
            jf.start()
            jf.setup(addon.url)
            SCENARIOS[name](jf, addon, c)
        except Exception as e:
            c.failures.append(f"error: {e}")
            traceback.print_exc()
        finally:
            jf.remove()
            if not a.keep:
                shutil.rmtree(work, ignore_errors=True)
        results[name] = (c.failures, time.time() - t0)

    bad = 0
    print()
    for name, (failures, secs) in results.items():
        known = KNOWN.get(name)
        if not failures:
            status = "PASS" if not known else "PASS (listed as known failure: remove it)"
        elif known:
            status = f"KNOWN FAIL ({known})"
        else:
            status = "FAIL"
            bad += 1
        print(f"{status:<12} {name} ({secs:.0f} s)")
        for f in failures:
            print(f"    - {f}")
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
