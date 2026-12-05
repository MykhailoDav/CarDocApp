"""Stage 2 and 3 of the pipeline: the prompt sent to the model and the checks on what comes back.

Kept free of HTTP and FastAPI so the rules can be unit tested without a server or a network.
"""

from __future__ import annotations

from typing import Any

from .context import ExplainContext
from .dtc import SYSTEM_NAMES_UK

SEVERITIES = ("low", "medium", "high", "critical")
DRIVE_ADVICE = ("ok", "caution", "stop")
MAX_LIST_ITEMS = 5

DISCLAIMER = (
    "Пояснення згенероване AI і є довідковим. Воно не замінює діагностику на СТО: "
    "перевірте причину вимірюванням, перш ніж міняти деталі."
)

SYSTEM_PROMPT = (
    "Ти досвідчений автодіагност. Пояснюєш водієві без технічної освіти, що означає код "
    "несправності OBD-II. Пиши українською, коротко і конкретно.\n"
    "Правила:\n"
    "1. Якщо в запиті є опис коду з довідника CarDoc, він має пріоритет над твоїми знаннями: "
    "title має йому відповідати.\n"
    "2. Якщо довідника немає і ти не знаєш точного значення коду (особливо коду виробника без "
    "марки авто), постав meaning_known=false, у summary прямо скажи, що значення невідоме, "
    "і не вигадуй його.\n"
    "3. Якщо надано поточні показники двигуна, використовуй тільки ті, що стосуються коду, і "
    "прямо скажи, підтверджують вони причину чи ні. Не роби висновків з показників, яких немає.\n"
    "4. Не давай інструкцій, що потребують зняття вузлів безпеки (подушки, гальма) без СТО."
)

# JSON Schema for Gemini structured output. The backend still re-validates every field below,
# because schema-valid JSON is not necessarily sensible JSON.
RESPONSE_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {
        "meaning_known": {
            "type": "boolean",
            "description": "true, якщо значення коду відоме з довідника або достеменно відоме тобі",
        },
        "title": {"type": "string", "description": "Назва несправності, до 80 символів"},
        "severity": {"type": "string", "enum": list(SEVERITIES)},
        "drive_advice": {"type": "string", "enum": list(DRIVE_ADVICE)},
        "summary": {"type": "string", "description": "2-4 речення простою мовою"},
        "possible_causes": {"type": "array", "items": {"type": "string"}, "maxItems": MAX_LIST_ITEMS},
        "recommended_actions": {"type": "array", "items": {"type": "string"}, "maxItems": MAX_LIST_ITEMS},
    },
    "required": [
        "meaning_known",
        "title",
        "severity",
        "drive_advice",
        "summary",
        "possible_causes",
        "recommended_actions",
    ],
}


class InvalidModelOutputError(ValueError):
    """The model answered, but not with something we can show to a driver."""


def _format_value(value: float) -> str:
    return f"{value:.0f}" if value.is_integer() else f"{value:.1f}"


def build_user_prompt(context: ExplainContext) -> str:
    lines = [
        f"Код несправності: {context.code}",
        f"Система за першою літерою: {SYSTEM_NAMES_UK[context.system]}",
    ]

    if context.catalog is not None:
        lines.append(f"Опис з довідника CarDoc: {context.catalog.uk}")
        if context.catalog.en:
            lines.append(f"Оригінальна назва (SAE): {context.catalog.en}")
    else:
        lines.append("У довіднику CarDoc цього коду немає.")

    if context.vehicle_label:
        lines.append(f"Автомобіль: {context.vehicle_label}")
        lines.append(
            "Якщо для цієї марки чи двигуна є типові причини цього коду, назви їх першими. "
            "Якщо особливостей не знаєш, не вигадуй їх."
        )

    if context.manufacturer_specific:
        lines.append("Це код виробника: загальні словники для нього ненадійні.")

    if context.readings:
        values = "; ".join(f"{r.name} = {_format_value(r.value)} {r.unit}".strip() for r in context.readings)
        lines.append(f"Поточні показники двигуна в момент запиту: {values}")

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

    meaning_known = raw.get("meaning_known")
    if not isinstance(meaning_known, bool):
        raise InvalidModelOutputError("Поле meaning_known має бути true або false.")

    return {
        "meaning_known": meaning_known,
        "title": _clean_text(raw.get("title"), "title", 120),
        "severity": severity,
        "drive_advice": drive_advice,
        "summary": _clean_text(raw.get("summary"), "summary", 1200),
        "possible_causes": _clean_list(raw.get("possible_causes"), "possible_causes"),
        "recommended_actions": _clean_list(raw.get("recommended_actions"), "recommended_actions"),
    }


def decide_status(context: ExplainContext, parsed: dict[str, Any]) -> str:
    """Stage 3: is this a usable answer? "ok" or "insufficient_data".

    A rule, not the model, has the last word in two cases. A code found in the catalog has a known
    meaning whatever the model says. A manufacturer code that is not in the catalog and comes
    without a make cannot be known by anyone, so a confident model answer there is a guess.
    """
    if context.catalog is not None:
        return "ok"
    if context.manufacturer_specific and not context.vehicle_make_known:
        return "insufficient_data"
    return "ok" if parsed["meaning_known"] else "insufficient_data"
