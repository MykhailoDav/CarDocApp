"""Prompt for the explain scenario and validation of what the model sends back.

Kept free of HTTP and FastAPI so the rules can be unit tested without a server or a network.
"""

from __future__ import annotations

from typing import Any

from .dtc import SYSTEM_NAMES_UK, is_manufacturer_specific, system_of

SEVERITIES = ("low", "medium", "high", "critical")
DRIVE_ADVICE = ("ok", "caution", "stop")
MAX_LIST_ITEMS = 5

DISCLAIMER = (
    "Пояснення згенероване AI і є довідковим. Воно не замінює діагностику на СТО: "
    "перевірте причину вимірюванням, перш ніж міняти деталі."
)

SYSTEM_PROMPT = (
    "Ти досвідчений автодіагност. Пояснюєш водієві без технічної освіти, що означає код "
    "несправності OBD-II. Пиши українською, коротко і конкретно. Не вигадуй: якщо код залежить "
    "від виробника або ти не впевнений у його значенні, прямо скажи про це в summary. "
    "Не давай інструкцій, що потребують зняття вузлів безпеки (подушки, гальма) без СТО."
)

# JSON Schema for Gemini structured output. The backend still re-validates every field below,
# because schema-valid JSON is not necessarily sensible JSON.
RESPONSE_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "title": {"type": "string", "description": "Назва несправності, до 80 символів"},
        "severity": {"type": "string", "enum": list(SEVERITIES)},
        "drive_advice": {"type": "string", "enum": list(DRIVE_ADVICE)},
        "summary": {"type": "string", "description": "2-4 речення простою мовою"},
        "possible_causes": {"type": "array", "items": {"type": "string"}, "maxItems": MAX_LIST_ITEMS},
        "recommended_actions": {"type": "array", "items": {"type": "string"}, "maxItems": MAX_LIST_ITEMS},
    },
    "required": ["title", "severity", "drive_advice", "summary", "possible_causes", "recommended_actions"],
}


class InvalidModelOutputError(ValueError):
    """The model answered, but not with something we can show to a driver."""


def _clean_field(value: str | None, max_len: int) -> str | None:
    """Single line, no control characters, bounded length: these values end up inside a prompt."""
    if value is None:
        return None
    text = "".join(ch if ch.isprintable() else " " for ch in value)
    text = " ".join(text.split())[:max_len]
    return text or None


def vehicle_label(vehicle: dict[str, Any] | None) -> str | None:
    """'Renault Grand Espace 2010', or None when nothing useful is known."""
    if not vehicle:
        return None
    parts = [
        _clean_field(vehicle.get("make"), 40),
        _clean_field(vehicle.get("model"), 60),
        str(vehicle["year"]) if vehicle.get("year") else None,
    ]
    label = " ".join(part for part in parts if part)
    return label or None


def build_user_prompt(code: str, vehicle: dict[str, Any] | None = None) -> str:
    system = SYSTEM_NAMES_UK[system_of(code)]
    lines = [
        f"Код несправності: {code}",
        f"Система за першою літерою: {system}",
    ]
    label = vehicle_label(vehicle)
    if label:
        lines.append(f"Автомобіль: {label}")
        lines.append(
            "Якщо для цієї марки чи двигуна є типові причини цього коду, назви їх першими. "
            "Якщо особливостей не знаєш, не вигадуй їх."
        )
    if is_manufacturer_specific(code):
        lines.append("Це код виробника: загальні словники для нього ненадійні.")
    lines.append(
        "Поясни, що означає код, наскільки це серйозно (severity), чи можна їхати далі "
        "(drive_advice: ok, caution або stop), назви до 5 ймовірних причин і до 5 кроків для водія."
    )
    return "\n".join(lines)


def _clean_text(value: Any, field: str, max_len: int) -> str:
    if not isinstance(value, str) or not value.strip():
        raise InvalidModelOutputError(f"Поле {field} порожнє або не є рядком.")
    text = " ".join(value.split())
    return text[:max_len]


def _clean_list(value: Any, field: str) -> list[str]:
    if not isinstance(value, list):
        raise InvalidModelOutputError(f"Поле {field} не є списком.")
    items = [" ".join(item.split()) for item in value if isinstance(item, str) and item.strip()]
    return items[:MAX_LIST_ITEMS]


def parse_explanation(raw: Any) -> dict[str, Any]:
    """Checks and normalises the model's JSON. Raises InvalidModelOutputError."""
    if not isinstance(raw, dict):
        raise InvalidModelOutputError("Відповідь моделі не є JSON-об'єктом.")

    severity = raw.get("severity")
    if severity not in SEVERITIES:
        raise InvalidModelOutputError("Невідоме значення severity.")

    drive_advice = raw.get("drive_advice")
    if drive_advice not in DRIVE_ADVICE:
        raise InvalidModelOutputError("Невідоме значення drive_advice.")

    return {
        "title": _clean_text(raw.get("title"), "title", 120),
        "severity": severity,
        "drive_advice": drive_advice,
        "summary": _clean_text(raw.get("summary"), "summary", 1200),
        "possible_causes": _clean_list(raw.get("possible_causes"), "possible_causes"),
        "recommended_actions": _clean_list(raw.get("recommended_actions"), "recommended_actions"),
    }
