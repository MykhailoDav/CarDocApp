"""Stage 1 of the pipeline: turn a validated request into everything the prompt may use.

No AI and no HTTP here. Every value that ends up in a prompt passes through this module, which is
where it is cleaned and bounded.
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Any

from .catalog import CatalogEntry, DtcCatalog
from .dtc import is_manufacturer_specific, system_of

MAX_READINGS = 12


@dataclass(frozen=True)
class Reading:
    name: str
    value: float
    unit: str


@dataclass(frozen=True)
class ExplainContext:
    code: str
    system: str
    manufacturer_specific: bool
    vehicle_label: str | None
    vehicle_make_known: bool
    catalog: CatalogEntry | None
    readings: tuple[Reading, ...]


def clean_field(value: Any, max_len: int) -> str | None:
    """Single line, no control characters, bounded length: these values end up inside a prompt."""
    if not isinstance(value, str):
        return None
    text = "".join(ch if ch.isprintable() else " " for ch in value)
    text = " ".join(text.split())[:max_len]
    return text or None


def vehicle_label(vehicle: dict[str, Any] | None) -> str | None:
    """'Renault Grand Espace 2010', or None when nothing useful is known."""
    if not vehicle:
        return None
    parts = [
        clean_field(vehicle.get("make"), 40),
        clean_field(vehicle.get("model"), 60),
        str(vehicle["year"]) if vehicle.get("year") else None,
    ]
    label = " ".join(part for part in parts if part)
    return label or None


def clean_readings(readings: list[dict[str, Any]] | None) -> tuple[Reading, ...]:
    """Drops unnamed or non-finite values and duplicates by name, keeps at most MAX_READINGS."""
    result: list[Reading] = []
    seen: set[str] = set()
    for raw in readings or []:
        name = clean_field(raw.get("name"), 40)
        value = raw.get("value")
        if not name or isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
            continue
        key = name.casefold()
        if key in seen:
            continue
        seen.add(key)
        result.append(Reading(name=name, value=float(value), unit=clean_field(raw.get("unit"), 12) or ""))
        if len(result) == MAX_READINGS:
            break
    return tuple(result)


def prepare_context(
    code: str,
    vehicle: dict[str, Any] | None,
    readings: list[dict[str, Any]] | None,
    catalog: DtcCatalog,
    use_catalog: bool = True,
) -> ExplainContext:
    return ExplainContext(
        code=code,
        system=system_of(code),
        manufacturer_specific=is_manufacturer_specific(code),
        vehicle_label=vehicle_label(vehicle),
        vehicle_make_known=bool(vehicle and clean_field(vehicle.get("make"), 40)),
        catalog=catalog.lookup(code) if use_catalog else None,
        readings=clean_readings(readings),
    )
