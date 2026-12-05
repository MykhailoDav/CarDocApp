import asyncio

import pytest

from app.catalog import CatalogEntry, DtcCatalog
from app.config import load_settings
from app.explain import InvalidModelOutputError
from app.pipeline import explain_code

CATALOG = DtcCatalog({"P0401": CatalogEntry("P0401", "Недостатня витрата у системі EGR", "EGR Flow Insufficient")})

OUTPUT = {
    "meaning_known": True,
    "title": "Недостатня витрата EGR",
    "severity": "medium",
    "drive_advice": "caution",
    "summary": "Клапан EGR пропускає замало газів.",
    "possible_causes": ["Закоксований клапан"],
    "recommended_actions": ["Перевірити клапан"],
}


def run(code="P0401", vehicle=None, readings=None, use_catalog=True, output=None):
    seen = {}

    async def generate(settings, system_prompt, user_prompt, schema):
        seen["prompt"] = user_prompt
        return output if output is not None else OUTPUT

    result = asyncio.run(
        explain_code(
            load_settings(),
            CATALOG,
            generate,
            code=code,
            vehicle=vehicle,
            readings=readings,
            use_catalog=use_catalog,
        )
    )
    return result, seen["prompt"]


def test_grounded_answer_reports_the_catalog_match():
    result, prompt = run()
    assert result["status"] == "ok"
    assert result["grounding"] == {
        "catalog_match": True,
        "catalog_title": "Недостатня витрата у системі EGR",
        "readings_used": 0,
    }
    assert "довідника CarDoc" in prompt


def test_baseline_mode_skips_the_catalog():
    result, prompt = run(use_catalog=False)
    assert result["grounding"]["catalog_match"] is False
    assert "Опис з довідника" not in prompt


def test_readings_are_counted_and_sent():
    result, prompt = run(readings=[{"name": "Температура ОР", "value": 62, "unit": "°C"}])
    assert result["grounding"]["readings_used"] == 1
    assert "Температура ОР = 62 °C" in prompt


def test_unknown_manufacturer_code_is_reported_honestly():
    result, _ = run(code="P1234")
    assert result["status"] == "insufficient_data"
    assert result["manufacturer_specific"] is True


def test_invalid_model_output_is_not_turned_into_a_result():
    with pytest.raises(InvalidModelOutputError):
        run(output={"title": "x"})
