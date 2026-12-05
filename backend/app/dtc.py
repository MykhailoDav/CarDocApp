"""OBD-II trouble code rules (SAE J2012), mirrored from CarDoc.Core.Dtc.DtcDecoder.

The mobile app and the backend must agree on what a valid code is, otherwise the phone would send
codes the server rejects. Same shape check, same manufacturer-specific rule.
"""

from __future__ import annotations

import re

_CODE_RE = re.compile(r"^[PCBU][0-3][0-9A-F]{3}$")

SYSTEMS = {
    "P": "powertrain",
    "C": "chassis",
    "B": "body",
    "U": "network",
}

SYSTEM_NAMES_UK = {
    "powertrain": "двигун і трансмісія",
    "chassis": "шасі",
    "body": "кузов",
    "network": "мережа обміну даними",
}


class InvalidCodeError(ValueError):
    """The input is not a five-character OBD-II code."""


def normalize_code(raw: str | None) -> str:
    """Uppercases, drops spaces and dashes, then checks the shape. Raises InvalidCodeError."""
    if raw is None:
        raise InvalidCodeError("Код помилки не передано.")

    text = re.sub(r"[\s\-]", "", raw).upper()
    if not text:
        raise InvalidCodeError("Код помилки порожній.")

    if not _CODE_RE.match(text):
        raise InvalidCodeError(
            "Невірний формат коду. Очікується літера P, C, B або U, цифра 0-3 і ще три "
            "шістнадцяткові символи, наприклад P0401."
        )

    return text


def system_of(code: str) -> str:
    return SYSTEMS[code[0]]


def is_manufacturer_specific(code: str) -> bool:
    """Only the make's own documentation knows what the code means.

    Second character 1 or 3, or 2 outside the powertrain: SAE J2012 gives B2xxx, C2xxx and U2xxx
    to the manufacturer (B223D is Mitsubishi's), while P2xxx is generic.
    """
    return code[1] in ("1", "3") or (code[1] == "2" and code[0] in ("B", "C", "U"))
