"""Exclusive local polling ownership and crash-safe at-most-once intake."""
import os
import sqlite3
import stat
import time
from pathlib import Path


class Progress:
    def __init__(self, directory, bot_id):
        root = Path(directory)
        if not root.is_absolute() or not isinstance(bot_id, int) or not 0 < bot_id < 2**52:
            raise ValueError("Invalid listener state location or bot id")
        root.mkdir(mode=0o700, parents=True, exist_ok=True)
        if root.resolve() != root or os.name != "nt" and (
                root.stat().st_uid != os.getuid() or stat.S_IMODE(root.stat().st_mode) & 0o077):
            raise ValueError("Listener state requires a private, owner-only directory")
        lock = root / f"bot-{bot_id}.lock"
        self.lock = lock.open("a+b")
        try:
            if os.name == "nt":
                import msvcrt
                self.lock.seek(0)
                msvcrt.locking(self.lock.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(self.lock.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.db = sqlite3.connect(root / f"bot-{bot_id}.sqlite")
            self.db.execute("PRAGMA synchronous=FULL")
            self.db.execute("CREATE TABLE IF NOT EXISTS cursor (id INTEGER PRIMARY KEY CHECK(id=1), "
                            "next INTEGER NOT NULL, confirmed INTEGER NOT NULL, updated INTEGER NOT NULL)")
            self.db.execute("CREATE TABLE IF NOT EXISTS cooldown (key TEXT PRIMARY KEY, expires INTEGER NOT NULL)")
        except Exception:
            self.lock.close()
            raise

    def offset(self):
        row = self.db.execute("SELECT next FROM cursor WHERE id=1").fetchone()
        return row[0] if row else 0

    def unconfirmed(self):
        row = self.db.execute("SELECT next, confirmed, updated FROM cursor WHERE id=1").fetchone()
        return row[0] if row and row[0] > row[1] and row[2] > time.time() - 7 * 86400 else None

    def observe(self, offset):
        if type(offset) is not int or not 0 <= offset <= 2**31:
            raise ValueError("Invalid server update cursor")
        # Do not keep resending an old, previously confirmed cursor. Telegram can
        # randomize IDs after a week; the API resets its authoritative cursor to zero.
        local = max(offset, self.unconfirmed() or 0) if offset else 0
        with self.db:
            if local == self.offset():
                self.db.execute("UPDATE cursor SET confirmed=? WHERE id=1", (offset,))
            else:
                self.db.execute("INSERT OR REPLACE INTO cursor VALUES(1,?,?,?)", (local, offset, int(time.time())))

    def take(self, update_id):
        if type(update_id) is not int or not 0 <= update_id < 2**31 or update_id < self.offset():
            return False
        # Commit before the first side effect. A crash may drop one question, never re-run it.
        with self.db:
            self.db.execute("INSERT INTO cursor VALUES(1,?,0,?) ON CONFLICT(id) DO UPDATE "
                            "SET next=excluded.next, updated=excluded.updated", (update_id + 1, int(time.time())))
        return True

    def allow_turn(self, key, seconds):
        with self.db:
            now = int(time.time())
            self.db.execute("DELETE FROM cooldown WHERE expires<=?", (now,))
            return self.db.execute("INSERT OR IGNORE INTO cooldown VALUES(?,?)", (key, now + seconds)).rowcount == 1

    def close(self):
        self.db.close()
        self.lock.close()
