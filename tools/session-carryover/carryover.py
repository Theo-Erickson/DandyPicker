"""Session Carry-over: browse Claude Code sessions from every DandyPicker profile,
read them, share a session into another profile's sidebar (both accounts then read and
continue the same chat), or package one up as a handoff note.

Runs a local web page on http://127.0.0.1:8765 (localhost only). Standard library only.
Transcripts are never changed. Sharing writes a session record into the receiving
profile's session folder, only while that profile is closed, and backs up anything it
overwrites or removes to ~/.claude/session-share/backups. Handoff notes go to ~/.claude/handoffs.
"""
import glob
import json
import os
import re
import subprocess
import sys
import threading
import time
import webbrowser
from datetime import datetime
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

HOME = os.path.expanduser("~")
PROJECTS = os.path.join(HOME, ".claude", "projects")
HANDOFFS = os.path.join(HOME, ".claude", "handoffs")
HERE = os.path.dirname(os.path.abspath(__file__))
PROFILES_JSON = os.path.normpath(os.path.join(HERE, "..", "..", "profiles.json"))
APPDATA = os.environ.get("APPDATA", os.path.join(HOME, "AppData", "Roaming"))
LOCALAPPDATA = os.environ.get("LOCALAPPDATA", os.path.join(HOME, "AppData", "Local"))
PORT = int(os.environ.get("CARRYOVER_PORT", "8765"))

TAIL_BYTES = 400_000
HEAD_LINES = 300


# ---------------------------------------------------------------- on-disk index cache
# Reading hundreds of transcripts and records from a cold disk is slow, so what was learned
# about each file is kept, keyed by its modified time and size, and only changed files are re-read.

CACHE_FILE = os.path.join(HOME, ".claude", "session-share", "index-cache.json")
_disk = {"data": None, "dirty": False, "lock": threading.Lock()}


def _cache():
    if _disk["data"] is None:
        try:
            with open(CACHE_FILE, encoding="utf-8") as f:
                _disk["data"] = json.load(f)
        except Exception:
            _disk["data"] = {}
    return _disk["data"]


def cache_get(kind, path, key):
    hit = _cache().get(kind + "|" + path)
    return hit[1] if hit and hit[0] == list(key) else None


def cache_put(kind, path, key, val):
    with _disk["lock"]:
        _cache()[kind + "|" + path] = [list(key), val]
        _disk["dirty"] = True


def cache_save():
    with _disk["lock"]:
        if not _disk["dirty"]:
            return
        live = {k: v for k, v in _cache().items() if os.path.exists(k.split("|", 1)[1])}
        os.makedirs(os.path.dirname(CACHE_FILE), exist_ok=True)
        tmp = CACHE_FILE + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(live, f)
        os.replace(tmp, CACHE_FILE)
        _disk["data"], _disk["dirty"] = live, False


# ---------------------------------------------------------------- profiles / app records

def _has_records(root):
    return bool(glob.glob(os.path.join(root, "claude-code-sessions", "*", "*", "local_*.json")))


def load_profiles():
    """DandyPicker profiles -> [{name, dataDir, root, sessionsDir, account}].

    root is the folder Claude really uses. Claude is an MSIX app, so Windows may keep a
    profile's files in the package's private AppData instead of the path in profiles.json.
    sessionsDir is the signed-in account's record folder (the one written most recently).
    """
    try:
        with open(PROFILES_JSON, encoding="utf-8") as f:
            raw = json.load(f)
    except Exception:
        raw = [{"name": "Default", "dataDir": ""}]
    packages = glob.glob(os.path.join(LOCALAPPDATA, "Packages", "Claude_*", "LocalCache", "Roaming"))
    profiles = []
    for p in raw:
        data_dir = os.path.normpath(p.get("dataDir") or os.path.join(APPDATA, "Claude"))
        root = data_dir
        for pk in packages:
            cand = os.path.join(pk, os.path.basename(data_dir))
            if _has_records(cand):
                root = cand
                break
        sessions_dir, newest = None, -1
        for d in glob.glob(os.path.join(root, "claude-code-sessions", "*", "*")):
            recs = glob.glob(os.path.join(d, "local_*.json"))
            mt = max((os.path.getmtime(r) for r in recs), default=-1)
            if mt > newest:
                sessions_dir, newest = d, mt
        account = sessions_dir.replace("\\", "/").split("/")[-2][:8] if sessions_dir else ""
        profiles.append({"name": p.get("name", "?"), "dataDir": data_dir, "root": root,
                         "sessionsDir": sessions_dir, "account": account,
                         # the key Claude files this account's sidebar groups under: "<account>/<org>"
                         "scope": "/".join(sessions_dir.replace("\\", "/").split("/")[-2:]) if sessions_dir else "",
                         "config": os.path.join(root, "claude_desktop_config.json")})
    return profiles


def profile_by_name(name):
    for p in load_profiles():
        if p["name"] == name:
            return p
    raise ValueError(f"no profile called {name!r}")


_records = {"at": 0, "map": {}, "byApp": {}}


def sidebar_parent(rec):
    """The session this one is nested under in the sidebar, the way Claude works it out:
    a parent you set by moving it, else the session it was forked from, else the one that started it."""
    if rec.get("displayParentSessionId"):
        return rec["displayParentSessionId"]
    if rec.get("lineageDetached"):
        return None
    if rec.get("forkedFromSessionId"):
        return rec["forkedFromSessionId"]
    return (rec.get("spawnedFrom") or {}).get("sessionId")


def invalidate_records():
    _records["at"] = 0


def app_records():
    """cliSessionId -> list of {profile, title, archived, appSessionId, account, file, lastActivityAt}."""
    if time.time() - _records["at"] < 60:
        return _records["map"]
    m, by_app = {}, {}
    for prof in load_profiles():
        for f in glob.glob(os.path.join(prof["root"], "claude-code-sessions", "*", "*", "local_*.json")):
            try:
                st = os.stat(f)
                key = (st.st_mtime, st.st_size)
                r = cache_get("rec", f, key)
                if r is None or "parent" not in r:
                    with open(f, encoding="utf-8") as fh:
                        full = json.load(fh)
                    r = {k: full.get(k) for k in ("title", "isArchived", "sessionId", "lastActivityAt",
                                                  "cliSessionId", "priorCliSessionIds", "cwd")}
                    r["parent"] = sidebar_parent(full)
                    cache_put("rec", f, key, r)
            except Exception:
                continue
            rec = {
                "profile": prof["name"],
                "account": f.replace("\\", "/").split("/")[-3][:8],
                "title": r.get("title") or "",
                "archived": bool(r.get("isArchived")),
                "appSessionId": r.get("sessionId"),
                "file": f,
                "lastActivityAt": r.get("lastActivityAt") or 0,
                "cwd": r.get("cwd") or "",
                "parent": r.get("parent"),
            }
            by_app.setdefault(rec["appSessionId"], []).append(rec)
            for cid in [r.get("cliSessionId")] + list(r.get("priorCliSessionIds") or []):
                if cid:
                    m.setdefault(cid, []).append(rec)
    _records.update(at=time.time(), map=m, byApp=by_app)
    cache_save()
    return m


# ---------------------------------------------------------------- running profiles / open sessions

_procs = {"at": 0, "val": None}


def running_state():
    """{'profiles': set of running profile names, 'open': {cliSessionId: profile name}} (cached 5s)."""
    if _procs["val"] and time.time() - _procs["at"] < 5:
        return _procs["val"]
    ps = ("Get-CimInstance Win32_Process -Filter \"Name='claude.exe' or Name='claude-desktop.exe'\" | "
          "ForEach-Object { $_.CommandLine }")
    try:
        out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True,
                             timeout=20, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)).stdout
    except Exception:
        out = ""
    profiles = load_profiles()
    by_base = {os.path.basename(p["dataDir"]).lower(): p["name"] for p in profiles}
    default_name = next((p["name"] for p in profiles
                         if os.path.normcase(p["dataDir"]) == os.path.normcase(os.path.join(APPDATA, "Claude"))), None)
    running, open_ = set(), {}
    for line in out.splitlines():
        line = line.strip()
        if not line or "--type=" in line:
            continue
        if "claude-desktop.exe" in line.lower():
            mdir = re.search(r'--user-data-dir="?([^"]+?)"?(\s|$)', line)
            name = by_base.get(os.path.basename(os.path.normpath(mdir.group(1))).lower()) if mdir else default_name
            if name:
                running.add(name)
            continue
        mres = re.search(r"--(?:resume|session-id)[= ]\"?([0-9a-f-]{36})", line)
        mexe = re.search(r"Roaming[\\/]([^\\/]+)[\\/]claude-code[\\/]", line)
        if mres:
            open_[mres.group(1)] = by_base.get(mexe.group(1).lower(), "?") if mexe else "?"
    val = {"profiles": running, "open": open_}
    _procs.update(at=time.time(), val=val)
    return val


# ---------------------------------------------------------------- transcripts

def _text_of(content):
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "\n".join(b.get("text", "") for b in content if isinstance(b, dict) and b.get("type") == "text")
    return ""


def _is_real_prompt(o):
    if o.get("type") != "user" or o.get("isMeta") or o.get("isSidechain"):
        return False
    t = _text_of((o.get("message") or {}).get("content")).strip()
    return bool(t) and not t.startswith("<")


_index_cache = {}


def scan_session(path):
    """Fast metadata from the head and tail of a transcript."""
    st = os.stat(path)
    key = (st.st_mtime, st.st_size)
    hit = _index_cache.get(path)
    if hit and hit[0] == key:
        return hit[1]
    disk = cache_get("scan", path, key)
    if disk is not None:
        _index_cache[path] = (key, disk)
        return disk
    info = {"title": "", "cwd": "", "branch": "", "first": "", "created": "", "entry": ""}
    with open(path, "rb") as f:
        for i, line in enumerate(f):
            if i >= HEAD_LINES:
                break
            _absorb(info, line, head=True)
        if st.st_size > TAIL_BYTES:
            f.seek(st.st_size - TAIL_BYTES)
            f.readline()
        else:
            f.seek(0)
        for line in f:
            _absorb(info, line, head=False)
    sid = os.path.basename(path)[:-6]
    info.update(id=sid, path=path, project=os.path.basename(os.path.dirname(path)),
                size=st.st_size, modified=datetime.fromtimestamp(st.st_mtime).isoformat(timespec="minutes"))
    _index_cache[path] = (key, info)
    cache_put("scan", path, key, info)
    return info


def _absorb(info, line, head):
    try:
        o = json.loads(line)
    except Exception:
        return
    t = o.get("type")
    if t == "custom-title" and o.get("customTitle"):
        info["title"] = o["customTitle"]
    elif t in ("ai-title", "summary") and not info["title"]:
        info["title"] = o.get("aiTitle") or o.get("summary") or ""
    elif t == "relocated" and o.get("relocatedCwd"):
        info["cwd"] = o["relocatedCwd"]
    if o.get("cwd") and not info["cwd"]:
        info["cwd"] = o["cwd"]
    if o.get("gitBranch"):
        info["branch"] = o["gitBranch"]
    if head and o.get("timestamp") and not info["created"]:
        info["created"] = o["timestamp"][:16]
    if head and o.get("entrypoint") and not info["entry"]:
        info["entry"] = o["entrypoint"]
    if head and not info["first"] and _is_real_prompt(o):
        info["first"] = _text_of(o["message"]["content"]).strip()[:300]


def list_sessions():
    recs = app_records()
    out = []
    for path in glob.glob(os.path.join(PROJECTS, "*", "*.jsonl")):
        try:
            s = dict(scan_session(path))
        except Exception:
            continue
        r = recs.get(s["id"], [])
        s["profiles"] = sorted({x["profile"] for x in r})
        if not s["title"]:
            s["title"] = next((x["title"] for x in r if x["title"]), "") or s["first"][:70] or "(untitled)"
        s["archived"] = bool(r) and all(x["archived"] for x in r)
        s["shared"] = len(s["profiles"]) > 1
        out.append(s)
    out.sort(key=lambda s: s["modified"], reverse=True)
    cache_save()
    return out


def safe_path(p):
    p = os.path.abspath(p or "")
    root = os.path.abspath(PROJECTS)
    if not p.startswith(root + os.sep) or not p.endswith(".jsonl") or not os.path.isfile(p):
        raise ValueError("not a session transcript")
    return p


def _short(v, n):
    v = v if isinstance(v, str) else json.dumps(v, ensure_ascii=False)
    return v if len(v) <= n else v[:n] + " …"


def _tool_label(b):
    inp = b.get("input") or {}
    for k in ("file_path", "command", "pattern", "url", "description", "prompt", "query"):
        if inp.get(k):
            return f"{b.get('name')}: {_short(str(inp[k]).splitlines()[0], 160)}"
    return b.get("name", "tool")


def read_session(path):
    """Full parse: chat items, stats, files touched, models."""
    items, files, models = [], {}, {}
    stats = {"prompts": 0, "replies": 0, "tools": 0}
    pending = {}
    first_ts = last_ts = ""
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            try:
                o = json.loads(line)
            except Exception:
                continue
            t = o.get("type")
            if t not in ("user", "assistant") or o.get("isSidechain"):
                continue
            ts = (o.get("timestamp") or "")[:16]
            first_ts = first_ts or ts
            last_ts = ts or last_ts
            msg = o.get("message") or {}
            content = msg.get("content")
            if t == "user":
                if _is_real_prompt(o):
                    stats["prompts"] += 1
                    items.append({"role": "user", "ts": ts, "text": _text_of(content).strip()})
                elif isinstance(content, list):
                    for b in content:
                        if isinstance(b, dict) and b.get("type") == "tool_result" and b.get("tool_use_id") in pending:
                            res = b.get("content")
                            res = _text_of(res) if isinstance(res, list) else (res or "")
                            pending.pop(b["tool_use_id"])["result"] = _short(str(res), 800)
                continue
            if msg.get("model"):
                models[msg["model"]] = models.get(msg["model"], 0) + 1
            for b in content if isinstance(content, list) else []:
                if not isinstance(b, dict):
                    continue
                if b.get("type") == "text" and b.get("text", "").strip():
                    stats["replies"] += 1
                    items.append({"role": "assistant", "ts": ts, "text": b["text"].strip()})
                elif b.get("type") == "tool_use":
                    stats["tools"] += 1
                    it = {"role": "tool", "ts": ts, "text": _tool_label(b), "result": ""}
                    pending[b.get("id")] = it
                    items.append(it)
                    fp = (b.get("input") or {}).get("file_path")
                    scratch = "\\temp\\claude\\" in (fp or "").lower().replace("/", "\\")
                    if fp and not scratch and b.get("name") in ("Edit", "Write", "MultiEdit", "NotebookEdit"):
                        files.setdefault(fp, {}).setdefault(b["name"], 0)
                        files[fp][b["name"]] += 1
    meta = dict(scan_session(path))
    recs = app_records().get(meta["id"], [])
    if not meta["title"]:
        meta["title"] = next((x["title"] for x in recs if x["title"]), "") or meta["first"][:70] or "(untitled)"
    profiles, reg, open_ = profile_status()
    app_id = recs[0]["appSessionId"] if recs else None
    chain = {meta["id"]}
    for c in (_records["byApp"].get(app_id, []) if app_id else []):
        r = _read_json(c["file"], {})
        chain |= {r.get("cliSessionId")} | set(r.get("priorCliSessionIds") or [])
    return {"meta": meta, "records": recs, "items": items, "stats": stats,
            "files": files, "models": models, "first": first_ts, "last": last_ts,
            "appSessionId": app_id, "profiles": profiles,
            "added": (reg.get(app_id) or {}).get("added", []) if app_id else [],
            "openIn": sorted({open_[c] for c in chain if c in open_})}


# ---------------------------------------------------------------- handoff

def slug(s):
    return re.sub(r"[^a-z0-9]+", "-", s.lower()).strip("-")[:50] or "session"


def build_handoff(s):
    m = s["meta"]
    profiles = ", ".join(sorted({f"{r['profile']} (account {r['account']})" for r in s["records"]})) or "unknown (no app record found)"
    lines = [f"# Handoff: {m['title']}", "",
             f"- **Carried over from:** {profiles}",
             f"- **Session id:** {m['id']}",
             f"- **Project folder:** {m['cwd'] or '?'}" + (f" (branch `{m['branch']}`)" if m["branch"] else ""),
             f"- **Active:** {s['first']} to {s['last']} (UTC)",
             f"- **Model(s):** {', '.join(s['models']) or '?'}",
             f"- **Full transcript:** `{m['path']}`",
             f"- **Size:** {s['stats']['prompts']} prompts, {s['stats']['replies']} replies, {s['stats']['tools']} tool calls",
             "", "## What was asked, in order", ""]
    prompts = [i for i in s["items"] if i["role"] == "user"]
    for n, p in enumerate(prompts, 1):
        lines.append(f"{n}. *({p['ts']})* " + _short(p["text"], 1500).replace("\n", "\n   "))
    if s["files"]:
        lines += ["", "## Files changed", ""]
        for fp, ops in sorted(s["files"].items()):
            lines.append(f"- `{fp}` ({', '.join(f'{k} x{v}' for k, v in ops.items())})")
    replies = [i for i in s["items"] if i["role"] == "assistant"]
    if replies:
        lines += ["", "## Where it ended (last reply)", "", _short(replies[-1]["text"], 6000)]
        earlier = replies[-4:-1]
        if earlier:
            lines += ["", "## Replies just before that", ""]
            for r in earlier:
                lines += [f"*({r['ts']})*", "", _short(r["text"], 1800), "", "---", ""]
    return "\n".join(lines).rstrip() + "\n"


def ai_summary(digest):
    instr = ("Below is a digest of a Claude Code session. Write a handoff summary for a new session that "
             "will continue this work: the goal, what was decided, what was built or changed, where it "
             "stopped, open questions, and the concrete next steps. Use short headed sections, under 400 words. "
             "Output only the summary.")
    os.makedirs(HANDOFFS, exist_ok=True)
    exe = "claude.cmd" if os.name == "nt" else "claude"
    r = subprocess.run([exe, "-p", instr, "--model", "haiku"], input=digest[:150_000], capture_output=True,
                       text=True, encoding="utf-8", cwd=HANDOFFS, timeout=300)
    if r.returncode != 0 or not r.stdout.strip():
        raise RuntimeError((r.stderr or r.stdout or "claude -p failed").strip()[:500])
    return r.stdout.strip()


def make_handoff(path, use_ai):
    s = read_session(path)
    body = build_handoff(s)
    if use_ai:
        summary = ai_summary(body)
        head, rest = body.split("\n## What was asked", 1)
        body = head + "\n## Summary\n\n" + summary + "\n\n## What was asked" + rest
    os.makedirs(HANDOFFS, exist_ok=True)
    out = os.path.join(HANDOFFS, f"{slug(s['meta']['title'])}-{s['meta']['id'][:8]}.md")
    with open(out, "w", encoding="utf-8") as f:
        f.write(body)
    prompt = (f"I'm continuing a session I started on my other Claude account: \"{s['meta']['title']}\". "
              f"Read the handoff at `{out}` first. The full transcript is at `{path}`; it is a large JSONL file, "
              f"so search it for details rather than reading it whole. Then tell me briefly where we left off "
              f"and what the next step is.")
    return {"file": out, "prompt": prompt, "cwd": s["meta"]["cwd"], "markdown": body}


# ---------------------------------------------------------------- sharing a session between profiles
#
# Both profiles read transcripts from the same ~/.claude/projects folder, so a session can live in
# both sidebars at once: each profile only needs its own record pointing at the same transcript.
# Only an approved list of fields is copied; anything tied to the other account (connectors,
# Remote Control, environments, linked sessions, artifacts) and anything that grants trust or
# permissions (permission modes, folder trust) is left for the receiving profile to set itself.

SHARE_DIR = os.path.join(HOME, ".claude", "session-share")
REGISTRY = os.path.join(SHARE_DIR, "registry.json")
BACKUPS = os.path.join(SHARE_DIR, "backups")

COPY_FIELDS = [
    "recordKind", "sessionId", "cliSessionId", "priorCliSessionIds", "priorCliSessionLeftAt",
    "lastAssistantCliSessionId", "lastAssistantUuid", "cliSessionIdsLeftSinceAnswer",
    "cwd", "originCwd", "gitAnchors", "gitAnchorsLookupOnly", "gitAnchorsFolderRealpath", "folderPlace",
    "createdAt", "lastActivityAt", "lastTurnEdgeAt", "lastFocusedAt", "indexedAt", "latestUserFrameAt",
    "model", "effort", "sessionSettings", "title", "titleSource", "titleSetAtMs", "titleTurn",
    "previousTitles", "completedTurns", "postTurnSummary", "postTurnSummaryFor", "lastTurnReport",
    "turnWrapUp", "branch", "sourceBranch", "worktreePath", "worktreeName", "workedBranches",
    "writtenBranches", "writtenRepositories", "shellFolders", "startAddedFolders",
    "requestedAdditionalFolders", "transcriptModelStates", "rewindEdges",
]
# What changes as a session is used: kept in step between the copies by Sync.
SYNC_FIELDS = [
    "cliSessionId", "priorCliSessionIds", "priorCliSessionLeftAt", "lastAssistantCliSessionId",
    "lastAssistantUuid", "cliSessionIdsLeftSinceAnswer", "lastActivityAt", "lastTurnEdgeAt",
    "latestUserFrameAt", "completedTurns", "postTurnSummary", "postTurnSummaryFor", "lastTurnReport",
    "turnWrapUp", "title", "titleSource", "titleSetAtMs", "titleTurn", "previousTitles",
    "transcriptModelStates", "rewindEdges", "model", "effort", "branch", "workedBranches",
    "writtenBranches", "writtenRepositories",
]


def _read_json(path, default):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return default


def _write_json(path, obj):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp-carryover"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=2)
    os.replace(tmp, path)


def _backup(path, tag):
    os.makedirs(BACKUPS, exist_ok=True)
    dest = os.path.join(BACKUPS, f"{time.strftime('%Y%m%d-%H%M%S')}-{tag}-{os.path.basename(path)}")
    with open(path, "rb") as src, open(dest, "wb") as dst:
        dst.write(src.read())
    return dest


def _require_closed(profile_name):
    if profile_name in running_state()["profiles"]:
        raise RuntimeError(f"Close the {profile_name} profile first (quit Claude in that window), then try again. "
                           "Claude only reads its session list when it starts, and could overwrite the change.")


def sanitize(rec):
    out = {k: rec[k] for k in COPY_FIELDS if k in rec}
    out["isArchived"] = False
    if isinstance(out.get("gitAnchors"), list):  # folder trust belongs to each profile
        out["gitAnchors"] = [{k: v for k, v in a.items() if k != "trustedAt"} for a in out["gitAnchors"] if isinstance(a, dict)]
    return out


def copies_of(app_session_id):
    app_records()
    return list(_records["byApp"].get(app_session_id, []))


def nest_parent(app_session_id, profile, will_exist=()):
    """Nearest ancestor that is (or is about to be) in this profile's sidebar, or None for top level.
    Only the nesting is carried over, not the fork/spawn links, so the copy never messages other sessions."""
    app_records()
    by_app = _records["byApp"]
    present = {a for a, cs in by_app.items() if any(c["profile"] == profile for c in cs)} | set(will_exist)
    reg = _read_json(REGISTRY, {})
    seen, cur = {app_session_id}, app_session_id
    for _ in range(25):
        copies = by_app.get(cur) or []
        # follow the session's own record, not a copy this tool added (its parent is only a display choice)
        added = set((reg.get(cur) or {}).get("added", []))
        originals = [c for c in copies if c["profile"] not in added] or copies
        nxt = next((c["parent"] for c in originals if c.get("parent")), None)
        if not nxt or nxt in seen:
            return None
        if nxt in present:
            return nxt
        seen.add(nxt)
        cur = nxt
    return None


def share(app_session_id, to_profile, will_exist=()):
    copies = copies_of(app_session_id)
    if not copies:
        raise ValueError("This session has no sidebar record in any profile to share from.")
    if any(c["profile"] == to_profile for c in copies):
        raise ValueError(f"It's already in {to_profile}'s sidebar. Use Sync to bring it up to date.")
    target = profile_by_name(to_profile)
    if not target["sessionsDir"]:
        raise ValueError(f"{to_profile} has no signed-in account folder yet. Open it and sign in once first.")
    _require_closed(to_profile)
    src = max(copies, key=lambda c: c["lastActivityAt"])
    rec = sanitize(_read_json(src["file"], {}))
    parent = nest_parent(app_session_id, to_profile, will_exist)
    if parent:
        rec["displayParentSessionId"] = parent
    dest = os.path.join(target["sessionsDir"], os.path.basename(src["file"]))
    uuid = app_session_id.replace("local_", "")
    if os.path.exists(os.path.join(target["sessionsDir"], "deleted_" + uuid)):
        raise ValueError(f"This session was deleted in {to_profile} before, and Claude remembers that, "
                         "so it would stay hidden there.")
    if os.path.exists(dest):
        _backup(dest, to_profile)
    _write_json(dest, rec)
    reg = _read_json(REGISTRY, {})
    entry = reg.setdefault(app_session_id, {"origin": src["profile"], "added": []})
    entry["title"] = rec.get("title", "")
    if to_profile not in entry["added"]:
        entry["added"].append(to_profile)
    _write_json(REGISTRY, reg)
    invalidate_records()
    return {"ok": True, "file": dest, "from": src["profile"], "nestedUnder": parent}


def renest(app_session_id, profile, parent):
    """Set the display parent on a copy this tool added (originals are never touched)."""
    reg = _read_json(REGISTRY, {})
    if profile not in (reg.get(app_session_id) or {}).get("added", []):
        raise ValueError("Only copies added by this tool are re-nested.")
    _require_closed(profile)
    c = next(c for c in copies_of(app_session_id) if c["profile"] == profile)
    rec = _read_json(c["file"], {})
    _backup(c["file"], profile)
    if parent:
        rec["displayParentSessionId"] = parent
    else:
        rec.pop("displayParentSessionId", None)
    _write_json(c["file"], rec)
    invalidate_records()


def sync(app_session_id):
    """Bring every copy of a shared session up to the most recently used one."""
    copies = copies_of(app_session_id)
    if len(copies) < 2:
        return {"updated": [], "skipped": [], "note": "Only in one sidebar; nothing to sync."}
    newest = max(copies, key=lambda c: c["lastActivityAt"])
    src = _read_json(newest["file"], {})
    running = running_state()["profiles"]
    updated, skipped = [], []
    for c in copies:
        if c is newest:
            continue
        cur = _read_json(c["file"], {})
        if all(cur.get(k) == src.get(k) for k in SYNC_FIELDS):
            continue
        if c["profile"] in running:
            skipped.append(f"{c['profile']} (open: close it to sync)")
            continue
        _backup(c["file"], c["profile"])
        for k in SYNC_FIELDS:
            if k in src:
                cur[k] = src[k]
        _write_json(c["file"], cur)
        updated.append(c["profile"])
    invalidate_records()
    return {"updated": updated, "skipped": skipped, "source": newest["profile"]}


def sync_all():
    reg = _read_json(REGISTRY, {})
    return {sid: sync(sid) for sid in reg}


def unshare(app_session_id, profile):
    """Remove a copy the tool added. The original record is never removed."""
    reg = _read_json(REGISTRY, {})
    entry = reg.get(app_session_id)
    if not entry or profile not in entry.get("added", []):
        raise ValueError(f"{profile}'s copy wasn't added by this tool, so it won't remove it.")
    _require_closed(profile)
    for c in copies_of(app_session_id):
        if c["profile"] == profile:
            bk = _backup(c["file"], profile)
            os.remove(c["file"])
            entry["added"].remove(profile)
            if not entry["added"]:
                reg.pop(app_session_id)
            _write_json(REGISTRY, reg)
            invalidate_records()
            return {"ok": True, "backup": bk}
    raise ValueError(f"No copy found in {profile}.")


# ---------------------------------------------------------------- linked folders
#
# A link ties a project folder to two or more profiles. Syncing a link (only when you click it)
# puts every chat from that folder in all the linked sidebars and brings shared copies up to the
# most recently used one. Profiles that are open are skipped and reported, never written to.

LINKS = os.path.join(SHARE_DIR, "links.json")


def _norm(p):
    return os.path.normcase(os.path.normpath(p or "")).rstrip("\\/")


def _in_folder(cwd, folder):
    c, f = _norm(cwd), _norm(folder)
    return bool(c) and (c == f or c.startswith(f + os.sep))


def get_links():
    return _read_json(LINKS, [])


def add_link(folder, profiles):
    folder = os.path.normpath(folder or "")
    names = {p["name"] for p in load_profiles()}
    profiles = [p for p in dict.fromkeys(profiles or []) if p in names]
    if not folder or len(profiles) < 2:
        raise ValueError("Pick a folder and at least two profiles to link.")
    links = get_links()
    for l in links:
        if _norm(l["folder"]) == _norm(folder):
            l["profiles"] = profiles
            break
    else:
        links.append({"folder": folder, "profiles": profiles, "created": time.strftime("%Y-%m-%d %H:%M"), "lastSync": None})
    _write_json(LINKS, links)
    return links


def remove_link(folder):
    """Forget the link. Chats already shared stay in each sidebar (remove them one by one if wanted)."""
    links = [l for l in get_links() if _norm(l["folder"]) != _norm(folder)]
    _write_json(LINKS, links)
    return links


# ---------------------------------------------------------------- sidebar groups
#
# Groups live in each profile's claude_desktop_config.json, per account:
#   preferences.epitaxyPrefs["dframe-group-scopes"][scope] = {groups:[{id,name,mode}], assignments:{"code:<id>": groupId}, order:{groupId:[...]}}
#   preferences.epitaxyPrefs["dframe-code-sections"][scope] = {sections:[{id (= group id), kind:"manual", name, order, ...}]}
# Groups are matched between accounts by name. Sync only fills gaps: a chat grouped in one profile
# and ungrouped in another goes into the same-named group there (made if missing). It never ungroups
# or moves a chat that is already in a group.

def _prefs(cfg):
    return cfg.setdefault("preferences", {}).setdefault("epitaxyPrefs", {})


def group_state(profile):
    """{appSessionId: group name} plus the group names this account has, for a profile."""
    cfg = _read_json(profile["config"], {})
    ep = _prefs(cfg)
    scope = (ep.get("dframe-group-scopes") or {}).get(profile["scope"]) or {}
    names = {g["id"]: g.get("name", "") for g in scope.get("groups", []) if isinstance(g, dict)}
    member = {}
    for key, gid in (scope.get("assignments") or {}).items():
        if key.startswith("code:") and gid in names:
            member[key[5:]] = names[gid]
    has_sections = bool(((ep.get("dframe-code-sections") or {}).get(profile["scope"]) or {}).get("sections"))
    return {"member": member, "groups": set(names.values()), "hasSections": has_sections}


def apply_groups(profile, moves):
    """moves: [(appSessionId, group name)]. Writes the profile's config once, after a backup."""
    _require_closed(profile["name"])
    path = profile["config"]
    cfg = _read_json(path, None)
    if cfg is None:
        raise RuntimeError(f"Couldn't read {profile['name']}'s settings file.")
    ep = _prefs(cfg)
    scope = ep.setdefault("dframe-group-scopes", {}).setdefault(profile["scope"], {})
    groups = scope.setdefault("groups", [])
    assign = scope.setdefault("assignments", {})
    order = scope.setdefault("order", {})
    secs_scope = ep.setdefault("dframe-code-sections", {}).setdefault(profile["scope"], {})
    sections = secs_scope.setdefault("sections", [])
    by_name = {g.get("name"): g["id"] for g in groups if isinstance(g, dict)}
    made = []
    for app_id, name in moves:
        if f"code:{app_id}" in assign:
            continue  # already grouped here: never moved
        gid = by_name.get(name)
        if not gid:
            gid = f"cg-{__import__('uuid').uuid4()}"
            groups.append({"id": gid, "name": name, "mode": "code"})
            by_name[name] = gid
            manual = [x for x in sections if x.get("kind") == "manual"]
            template = dict(manual[-1]) if manual else {
                "kind": "manual", "v": 2, "sortBy": "recency", "ascending": False,
                "show": {"metadata": False, "emptyGroups": False, "sideChats": False, "slack": True, "allRows": False}}
            sec = {**template, "id": gid, "name": name, "collapsed": False, "shown": True, "members": []}
            # new groups go after the existing ones, before the catch-all "sessions" list
            tail = [x for x in sections if x.get("kind") == "sessions"]
            rest = [x for x in sections if x.get("kind") != "sessions"]
            sections[:] = rest + [sec] + tail
            for i, x in enumerate(sections):
                x["order"] = i
            made.append(name)
        assign[f"code:{app_id}"] = gid
        if isinstance(order.get(gid), list):
            order[gid].append(f"code:{app_id}")
    _backup(path, profile["name"])
    tmp = path + ".tmp-carryover"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)
    os.replace(tmp, path)
    return made


def plan_groups(link, app_ids, will_exist, running):
    """Group moves for chats in this link: [{appSessionId, title, profile, group, create}], skipped."""
    profiles = {p["name"]: p for p in load_profiles() if p["name"] in link["profiles"] and p["sessionsDir"]}
    states = {n: group_state(p) for n, p in profiles.items()}
    titles = lambda a: max(_records["byApp"].get(a, [{}]), key=lambda c: c.get("lastActivityAt", 0)).get("title") or a
    moves, skipped = [], []
    for app_id in sorted(app_ids):
        named = {n: st["member"][app_id] for n, st in states.items() if app_id in st["member"]}
        if not named:
            continue
        if len(set(named.values())) > 1:
            skipped.append({"appSessionId": app_id, "title": titles(app_id), "profile": " / ".join(named),
                            "why": "in different groups (" + ", ".join(f"{k}: {v}" for k, v in named.items()) + "), left as is"})
            continue
        name = next(iter(named.values()))
        for n, st in states.items():
            if n in named or app_id not in will_exist.get(n, set()):
                continue
            item = {"appSessionId": app_id, "title": titles(app_id), "profile": n, "group": name,
                    "create": name not in st["groups"]}
            if n in running:
                skipped.append({**item, "why": "profile is open (group)"})
            elif not st["hasSections"]:
                skipped.append({**item, "why": "that profile has no sidebar layout yet; open it once"})
            else:
                moves.append(item)
    return moves, skipped


def plan_link(folder):
    """What a sync of this link would do, without writing anything."""
    link = next((l for l in get_links() if _norm(l["folder"]) == _norm(folder)), None)
    if not link:
        raise ValueError("That folder isn't linked.")
    app_records()
    running = running_state()["profiles"]
    profiles = {p["name"]: p for p in load_profiles()}
    plan = {"folder": link["folder"], "profiles": link["profiles"], "running": sorted(running & set(link["profiles"])),
            "add": [], "update": [], "inStep": 0, "skipped": []}
    for app_id, copies in _records["byApp"].items():
        mine = [c for c in copies if c["profile"] in link["profiles"]]
        if not mine or not any(_in_folder(c["cwd"], link["folder"]) for c in mine):
            continue
        newest = max(mine, key=lambda c: c["lastActivityAt"])
        title = newest["title"] or app_id
        if all(c["archived"] for c in mine):
            continue  # archived everywhere: leave it alone
        have = {c["profile"] for c in mine}
        for prof in link["profiles"]:
            if prof in have:
                continue
            target = profiles.get(prof)
            if not target or not target["sessionsDir"]:
                plan["skipped"].append({"title": title, "profile": prof, "why": "profile not signed in yet"})
            elif os.path.exists(os.path.join(target["sessionsDir"], "deleted_" + app_id.replace("local_", ""))):
                plan["skipped"].append({"title": title, "profile": prof, "why": "deleted in that profile before"})
            elif prof in running:
                plan["skipped"].append({"title": title, "profile": prof, "why": "profile is open"})
            else:
                plan["add"].append({"appSessionId": app_id, "title": title, "profile": prof, "from": newest["profile"]})
        if len(mine) > 1:
            src = _read_json(newest["file"], {})
            behind = [c for c in mine if c is not newest
                      and any(_read_json(c["file"], {}).get(k) != src.get(k) for k in SYNC_FIELDS)]
            for c in behind:
                if c["profile"] in running:
                    plan["skipped"].append({"title": title, "profile": c["profile"], "why": "profile is open"})
                else:
                    plan["update"].append({"appSessionId": app_id, "title": title, "profile": c["profile"], "from": newest["profile"]})
            if not behind:
                plan["inStep"] += 1
    # Nesting: what each added copy should sit under once this sync's additions exist.
    reg = _read_json(REGISTRY, {})
    adding = {}
    for a in plan["add"]:
        adding.setdefault(a["profile"], set()).add(a["appSessionId"])
    plan["renest"] = []
    titles = {a: max(cs, key=lambda c: c["lastActivityAt"])["title"] or a for a, cs in _records["byApp"].items()}
    for a in plan["add"]:
        a["nestUnder"] = nest_parent(a["appSessionId"], a["profile"], adding.get(a["profile"], ()))
        a["nestTitle"] = titles.get(a["nestUnder"]) if a["nestUnder"] else None
    for app_id, entry in reg.items():
        for prof in entry.get("added", []):
            if prof not in link["profiles"]:
                continue
            copy = next((c for c in _records["byApp"].get(app_id, []) if c["profile"] == prof), None)
            if not copy or not any(_in_folder(c["cwd"], link["folder"]) for c in _records["byApp"][app_id]):
                continue
            want = nest_parent(app_id, prof, adding.get(prof, ()))
            have = _read_json(copy["file"], {}).get("displayParentSessionId")
            if want != have:
                item = {"appSessionId": app_id, "title": titles.get(app_id, app_id), "profile": prof,
                        "nestUnder": want, "nestTitle": titles.get(want) if want else None}
                if prof in running:
                    plan["skipped"].append({**item, "why": "profile is open (nesting)"})
                else:
                    plan["renest"].append(item)
    # Groups: chats in this folder that are (or are about to be) in each linked sidebar.
    will_exist, in_link = {}, set()
    for app_id, copies in _records["byApp"].items():
        mine = [c for c in copies if c["profile"] in link["profiles"]]
        if mine and any(_in_folder(c["cwd"], link["folder"]) for c in mine) and not all(c["archived"] for c in mine):
            in_link.add(app_id)
            for c in mine:
                will_exist.setdefault(c["profile"], set()).add(app_id)
    for prof, ids in adding.items():
        will_exist.setdefault(prof, set()).update(ids)
    plan["group"], gskip = plan_groups(link, in_link, will_exist, running)
    plan["skipped"] += gskip
    for k in ("add", "update", "skipped", "group"):
        plan[k].sort(key=lambda x: (x["title"].lower(), x["profile"]))
    return plan


def sync_link(folder):
    plan = plan_link(folder)
    done = {"added": [], "updated": [], "renested": [], "grouped": [], "groupsMade": [], "failed": [], "skipped": plan["skipped"]}
    adding = {}
    for a in plan["add"]:
        adding.setdefault(a["profile"], set()).add(a["appSessionId"])
    for a in plan["add"]:
        try:
            share(a["appSessionId"], a["profile"], adding.get(a["profile"], ()))
            done["added"].append(a)
        except Exception as e:
            done["failed"].append({**a, "why": str(e)})
    for app_id in dict.fromkeys(u["appSessionId"] for u in plan["update"]):
        try:
            r = sync(app_id)
            done["updated"] += [u for u in plan["update"] if u["appSessionId"] == app_id and u["profile"] in r["updated"]]
        except Exception as e:
            done["failed"].append({"appSessionId": app_id, "why": str(e)})
    by_prof = {}
    for g in plan.get("group", []):
        by_prof.setdefault(g["profile"], []).append(g)
    for prof, items in by_prof.items():
        try:
            made = apply_groups(profile_by_name(prof), [(g["appSessionId"], g["group"]) for g in items])
            done["grouped"] += items
            done["groupsMade"] += [f"{m} ({prof})" for m in made]
        except Exception as e:
            done["failed"] += [{**g, "why": str(e)} for g in items]
    for n in plan.get("renest", []):
        try:
            renest(n["appSessionId"], n["profile"], n["nestUnder"])
            done["renested"].append(n)
        except Exception as e:
            done["failed"].append({**n, "why": str(e)})
    links = get_links()
    for l in links:
        if _norm(l["folder"]) == _norm(folder):
            l["lastSync"] = time.strftime("%Y-%m-%d %H:%M")
    _write_json(LINKS, links)
    invalidate_records()
    return done


def profile_status():
    st = running_state()
    reg = _read_json(REGISTRY, {})
    return [{"name": p["name"], "account": p["account"], "running": p["name"] in st["profiles"],
             "root": p["root"]} for p in load_profiles()], reg, st["open"]


# ---------------------------------------------------------------- web server

class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def _send(self, code, body, ctype="application/json"):
        data = body.encode("utf-8") if isinstance(body, str) else body
        self.send_response(code)
        self.send_header("Content-Type", ctype + "; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def _json(self, obj, code=200):
        self._send(code, json.dumps(obj, ensure_ascii=False))

    def do_GET(self):
        u = urlparse(self.path)
        q = parse_qs(u.query)
        try:
            if u.path == "/":
                with open(os.path.join(HERE, "index.html"), encoding="utf-8") as f:
                    return self._send(200, f.read(), "text/html")
            if u.path == "/api/sessions":
                return self._json({"sessions": list_sessions(),
                                   "profiles": [p["name"] for p in load_profiles()]})
            if u.path == "/api/profiles":
                profiles, reg, open_ = profile_status()
                return self._json({"profiles": profiles, "shared": reg, "links": get_links()})
            if u.path == "/api/link/plan":
                return self._json(plan_link(q.get("folder", [""])[0]))
            if u.path == "/api/session":
                return self._json(read_session(safe_path(q.get("path", [""])[0])))
            return self._json({"error": "not found"}, 404)
        except Exception as e:
            return self._json({"error": str(e)}, 400)

    def do_POST(self):
        u = urlparse(self.path)
        # Only accept requests from this page, not from other sites in the browser.
        origin = self.headers.get("Origin", "")
        if origin and origin not in (f"http://127.0.0.1:{PORT}", f"http://localhost:{PORT}"):
            return self._json({"error": "forbidden"}, 403)
        try:
            n = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(n) or b"{}")
            if u.path == "/api/handoff":
                return self._json(make_handoff(safe_path(body.get("path")), bool(body.get("ai"))))
            if u.path == "/api/share":
                return self._json(share(body["appSessionId"], body["to"]))
            if u.path == "/api/sync":
                return self._json(sync_all() if body.get("all") else sync(body["appSessionId"]))
            if u.path == "/api/link/add":
                return self._json({"links": add_link(body.get("folder"), body.get("profiles"))})
            if u.path == "/api/link/remove":
                return self._json({"links": remove_link(body.get("folder"))})
            if u.path == "/api/link/sync":
                return self._json(sync_link(body.get("folder")))
            if u.path == "/api/unshare":
                return self._json(unshare(body["appSessionId"], body["profile"]))
            if u.path == "/api/reveal":
                target = body.get("file") or ""
                if target.startswith(HANDOFFS) or target.startswith(PROJECTS):
                    subprocess.Popen(["explorer", "/select,", os.path.normpath(target)])
                    return self._json({"ok": True})
                return self._json({"error": "not allowed"}, 400)
            return self._json({"error": "not found"}, 404)
        except Exception as e:
            return self._json({"error": str(e)}, 400)


class Server(ThreadingHTTPServer):
    # On Windows, address reuse lets a second copy bind the same port silently, and the older copy
    # keeps answering. Without it, a second launch fails and says the tool is already open.
    allow_reuse_address = False
    daemon_threads = True


def main():
    url = f"http://127.0.0.1:{PORT}/"
    try:
        srv = Server(("127.0.0.1", PORT), Handler)
    except OSError:
        print(f"Session Carry-over is already running at {url}\n"
              "If you just updated it, close that other window first, then start it again.")
        if "--no-browser" not in sys.argv:
            webbrowser.open(url)
        sys.exit(1)
    print(f"Session Carry-over running at {url}  (Ctrl+C to stop)")
    if "--no-browser" not in sys.argv:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
