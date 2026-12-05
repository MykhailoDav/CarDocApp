"""The app's own trouble code reference, reused by the backend as grounding material.

The file is src/CarDoc.Core/Resources/dtc-codes.json - the same table the phone shows offline. One
source of truth: the backend reads it in place instead of keeping a copy that could drift.
"""

from __future__ import annotations

import json
import logging
from dataclasses import dataclass
from pathlib import Path

logger = logging.getLogger("cardoc.catalog")

DEFAULT_CATALOG_PATH = Path(__file__).resolve().parents[2] / "src" / "CarDoc.Core" / "Resources" / "dtc-codes.json"


@dataclass(frozen=True)
class CatalogEntry:
    code: str
    uk: str
    en: str


class DtcCatalog:
    def __init__(self, entries: dict[str, CatalogEntry]) -> None:
        self._entries = entries

    @classmethod
    def load(cls, path: Path) -> DtcCatalog:
        """Reads the JSON list. A missing or broken file gives an empty catalog, never a crash."""
        try:
            rows = json.loads(Path(path).read_text(encoding="utf-8"))
        except (OSError, ValueError) as exc:
            logger.warning("DTC catalog not loaded from %s: %s", path, exc)
            return cls({})

        entries: dict[str, CatalogEntry] = {}
        for row in rows if isinstance(rows, list) else []:
            if not isinstance(row, dict):
                continue
            code = str(row.get("code", "")).strip().upper()
            uk = str(row.get("uk", "")).strip()
            if code and uk and code not in entries:
                entries[code] = CatalogEntry(code=code, uk=uk, en=str(row.get("en", "")).strip())

        logger.info("DTC catalog: %d codes from %s", len(entries), path)
        return cls(entries)

    def lookup(self, code: str) -> CatalogEntry | None:
        return self._entries.get(code)

    def __len__(self) -> int:
        return len(self._entries)
