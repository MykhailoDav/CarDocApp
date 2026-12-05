import json
import math

from app.catalog import DEFAULT_CATALOG_PATH, DtcCatalog
from app.context import MAX_READINGS, clean_readings


def test_real_catalog_from_the_app_loads():
    catalog = DtcCatalog.load(DEFAULT_CATALOG_PATH)
    assert len(catalog) > 600
    assert catalog.lookup("P0401").uk.startswith("Недостатня витрата")
    assert catalog.lookup("P1234") is None


def test_missing_catalog_file_gives_an_empty_catalog(tmp_path):
    catalog = DtcCatalog.load(tmp_path / "nope.json")
    assert len(catalog) == 0
    assert catalog.lookup("P0401") is None


def test_broken_rows_are_skipped(tmp_path):
    path = tmp_path / "codes.json"
    path.write_text(json.dumps([{"code": "p0401", "uk": "EGR"}, {"code": ""}, "junk", {"code": "P0401", "uk": "дубль"}]), encoding="utf-8")
    catalog = DtcCatalog.load(path)
    assert len(catalog) == 1
    assert catalog.lookup("P0401").uk == "EGR"


def test_readings_drop_junk_and_duplicates():
    readings = clean_readings(
        [
            {"name": "Оберти", "value": 800, "unit": "об/хв"},
            {"name": "оберти", "value": 900, "unit": "об/хв"},
            {"name": "", "value": 1},
            {"name": "NaN", "value": math.nan},
            {"name": "Bool", "value": True},
            {"name": "Текст", "value": "90"},
            {"name": "Температура\nОР", "value": 90.5},
        ]
    )
    assert [r.name for r in readings] == ["Оберти", "Температура ОР"]
    assert readings[1].unit == ""


def test_readings_are_capped():
    readings = clean_readings([{"name": f"p{i}", "value": i} for i in range(30)])
    assert len(readings) == MAX_READINGS
