"""The explain pipeline: prepare context, ask the model, check and finish the result.

    prepare_context (context.py)  ->  build_user_prompt + generate (explain.py, gemini.py)
        ->  parse_explanation + decide_status (explain.py)  ->  response dict

The router calls explain_code and nothing else; the AI call is injected so tests replace it.
"""

from __future__ import annotations

from collections.abc import Awaitable, Callable
from typing import Any

from .catalog import DtcCatalog
from .config import Settings
from .context import prepare_context
from .explain import DISCLAIMER, RESPONSE_SCHEMA, SYSTEM_PROMPT, build_user_prompt, decide_status, parse_explanation

Generate = Callable[[Settings, str, str, dict[str, Any]], Awaitable[Any]]


async def explain_code(
    settings: Settings,
    catalog: DtcCatalog,
    generate: Generate,
    *,
    code: str,
    vehicle: dict[str, Any] | None,
    readings: list[dict[str, Any]] | None,
    use_catalog: bool,
) -> dict[str, Any]:
    """Raises GeminiError or InvalidModelOutputError; the router maps both to HTTP answers."""
    context = prepare_context(code, vehicle, readings, catalog, use_catalog)

    raw = await generate(settings, SYSTEM_PROMPT, build_user_prompt(context), RESPONSE_SCHEMA)
    parsed = parse_explanation(raw)
    status = decide_status(context, parsed)

    return {
        "code": context.code,
        "system": context.system,
        "manufacturer_specific": context.manufacturer_specific,
        "status": status,
        "title": parsed["title"],
        "severity": parsed["severity"],
        "drive_advice": parsed["drive_advice"],
        "vehicle_label": context.vehicle_label,
        "summary": parsed["summary"],
        "possible_causes": parsed["possible_causes"],
        "recommended_actions": parsed["recommended_actions"],
        "grounding": {
            "catalog_match": context.catalog is not None,
            "catalog_title": context.catalog.uk if context.catalog else None,
            "readings_used": len(context.readings),
        },
        "model": settings.gemini_model,
        "disclaimer": DISCLAIMER,
    }
