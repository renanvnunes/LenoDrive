"""Selos do LenoDrive no Nautilus: sincronizado / sincronizando / aguardando / não sincronizado.

Só lê a configuração e o estado do LenoDrive. As regras seguem Services/IgnoreRules.cs
e Services/SyncEngine.cs: ao mudar lá, mude aqui.
"""
import json
import os
import re
import stat

import gi

gi.require_version("Nautilus", "4.0")
from gi.repository import Gio, GLib, GObject, Nautilus  # noqa: E402

SYNCED = "lenodrive-synced"
IGNORED = "lenodrive-ignored"
SYNCING = "lenodrive-syncing"
WAITING = "lenodrive-waiting"
MARKER = ".leno-drive-ignore"  # IgnoreRules.Marker
TICKS_AT_EPOCH = 621355968000000000  # ticks do .NET em 1970-01-01


def _data_file(variable, fallback, name):
    base = os.environ.get(variable) or os.path.expanduser(fallback)
    return os.path.join(base, "lenodrive", name)


SETTINGS = _data_file("XDG_CONFIG_HOME", "~/.config", "settings.json")
STATE = _data_file("XDG_STATE_HOME", "~/.local/state", "sync-state.json")
PENDING = _data_file("XDG_STATE_HOME", "~/.local/state", "syncing.txt")


def _wildcard(pattern):
    return re.compile("".join(".*" if c == "*" else "." if c == "?" else re.escape(c) for c in pattern), re.S)


def _read_pending():
    """Caminhos pendentes (e suas pastas) da rodada em andamento."""
    try:
        with open(PENDING, encoding="utf-8-sig") as f:
            header, *paths = f.read().split("\n")
        pid = header.split()[0]
    except (OSError, ValueError):
        return set()
    if not os.path.exists(f"/proc/{int(pid)}"):  # sobra de um app que fechou no meio
        return set()
    busy = set()
    for path in paths:
        while path and path not in busy:
            busy.add(path)
            path = path.rpartition("/")[0]
    return busy


class Snapshot:
    """Configuração e estado, relidos só quando os arquivos mudam."""

    def __init__(self):
        self._stamp = None
        self.root = None

    def refresh(self):
        stamp = tuple(os.stat(p).st_mtime_ns if os.path.exists(p) else 0 for p in (SETTINGS, STATE, PENDING))
        if stamp == self._stamp:
            return
        try:
            with open(SETTINGS, encoding="utf-8-sig") as f:
                settings = json.load(f)
            state = {}
            if os.path.exists(STATE):
                with open(STATE, encoding="utf-8-sig") as f:
                    state = json.load(f)
        except (OSError, ValueError):
            return
        self._stamp = stamp
        self.busy = _read_pending()
        self.root = os.path.abspath(settings["LocalRoot"])
        self.folders = [f.strip("/") for f in settings.get("SelectedFolders", []) if f.strip("/")]
        patterns = [p.strip().strip("/") for p in settings.get("IgnoredPatterns", [])]
        self.names = {p for p in patterns if p and not any(c in p for c in "/*?")}
        self.wildcards = [_wildcard(p) for p in patterns if p and "/" not in p and ("*" in p or "?" in p)]
        self.paths = [_wildcard(p) for p in patterns if "/" in p]
        self.entries = state.get("Entries", {}) if state.get("LocalRoot") == self.root else {}

    def _matches(self, path):
        name = path.rsplit("/", 1)[-1]
        return (name in self.names
                or any(w.fullmatch(name) for w in self.wildcards)
                or any(p.fullmatch(path) for p in self.paths))

    @staticmethod
    def _temporary_or_invalid(name):
        return (name.endswith((".odpart", "~", ".partial", " ", "."))
                or name.startswith((".~lock.", ".goutputstream-", "~$"))
                or name.lower() in ("desktop.ini", "thumbs.db")
                or any(c in '\\:*?"<>|' for c in name))

    def emblem(self, full_path):
        """Selo do item, ou None (fora da pasta ou pasta só em parte marcada)."""
        if self.root is None or not full_path.startswith(self.root + os.sep):
            return None
        path = full_path[len(self.root) + 1:]
        try:
            info = os.lstat(full_path)
        except OSError:
            return None
        is_dir = stat.S_ISDIR(info.st_mode)

        selected = next((f for f in self.folders if path == f or path.startswith(f + "/")), None)
        if stat.S_ISLNK(info.st_mode):
            return IGNORED
        if selected is None:
            if not is_dir and "/" not in path:
                pass  # arquivos soltos na raiz sempre sincronizam
            elif is_dir and any(f.startswith(path + "/") for f in self.folders):
                return SYNCING if path in self.busy else None
            else:
                return IGNORED

        # Regras valem só abaixo da pasta marcada.
        parts = path.split("/")
        first = selected.count("/") + 1 if selected else 0
        for i in range(first, len(parts)):
            if self._temporary_or_invalid(parts[i]) or self._matches("/".join(parts[:i + 1])):
                return IGNORED
            # Pasta acima marcada: só o próprio marcador sincroniza.
            if i and parts[i] != MARKER and os.path.isfile(os.path.join(self.root, *parts[:i], MARKER)):
                return IGNORED

        if path in self.busy:
            return SYNCING
        entry = self.entries.get(path)
        if entry is None or entry["IsFolder"] != is_dir:
            return WAITING
        if not is_dir and (entry["LocalSize"] != info.st_size
                           or entry["LocalMtimeTicks"] != info.st_mtime_ns // 100 + TICKS_AT_EPOCH):
            return WAITING
        return SYNCED


class LenoDriveEmblems(GObject.GObject, Nautilus.InfoProvider):
    def __init__(self):
        super().__init__()
        self._snapshot = Snapshot()
        self._shown = {}  # uri -> arquivo já exibido, para atualizar o selo
        self._pending = 0
        self._monitors = []
        for path in (SETTINGS, STATE, PENDING):
            monitor = Gio.File.new_for_path(path).monitor_file(Gio.FileMonitorFlags.WATCH_MOVES, None)
            monitor.connect("changed", self._on_changed)
            self._monitors.append(monitor)

    def _on_changed(self, *_):
        if not self._pending:
            self._pending = GLib.timeout_add_seconds(2, self._invalidate)

    def _invalidate(self):
        self._pending = 0
        files, self._shown = list(self._shown.values()), {}
        for file in files:
            file.invalidate_extension_info()
        return GLib.SOURCE_REMOVE

    def update_file_info(self, file):
        if file.get_uri_scheme() != "file":
            return
        path = file.get_location().get_path()
        self._snapshot.refresh()
        root = self._snapshot.root
        if path is None or root is None or not path.startswith(root + os.sep):
            return
        if len(self._shown) > 5000:
            self._shown.clear()
        self._shown[file.get_uri()] = file
        emblem = self._snapshot.emblem(path)
        if emblem:
            file.add_emblem(emblem)
