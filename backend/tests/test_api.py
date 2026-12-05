"""End-to-end tests of the HTTP layer. Gemini is replaced, the network is never touched."""

import pytest

pytest.importorskip("fastapi")
pytest.importorskip("httpx")

from fastapi.testclient import TestClient  # noqa: E402

import app.main as main  # noqa: E402
from app.gemini import GeminiError  # noqa: E402

GOOD_OUTPUT = {
    "meaning_known": True,
    "title": "Недостатня витрата EGR",
    "severity": "medium",
    "drive_advice": "caution",
    "summary": "Клапан EGR пропускає замало газів.",
    "possible_causes": ["Закоксований клапан EGR"],
    "recommended_actions": ["Перевірити клапан EGR"],
}


@pytest.fixture
def client():
    return TestClient(main.app, raise_server_exceptions=False)


def fake_generate(result=None, error=None):
    async def _fake(settings, system_prompt, user_prompt, schema):
        if error is not None:
            raise error
        return result

    return _fake


def test_health(client):
    response = client.get("/health")
    assert response.status_code == 200
    assert response.json()["status"] == "ok"
    assert response.json()["catalog_entries"] > 600


def test_explain_success(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    response = client.post("/api/v1/dtc/explain", json={"code": "p0401"})
    assert response.status_code == 200
    body = response.json()
    assert body["code"] == "P0401"
    assert body["system"] == "powertrain"
    assert body["severity"] == "medium"
    assert body["request_id"]


@pytest.mark.parametrize("payload", [{}, {"code": ""}, {"code": "HELLO"}])
def test_explain_rejects_bad_input_with_readable_message(client, payload):
    response = client.post("/api/v1/dtc/explain", json=payload)
    assert response.status_code == 422
    error = response.json()["error"]
    assert error["code"] == "invalid_input"
    assert "Value error" not in error["message"]


@pytest.mark.parametrize(
    ("kind", "status"),
    [("not_configured", 503), ("unavailable", 503), ("timeout", 504), ("bad_response", 502)],
)
def test_explain_maps_ai_failures_without_leaking_details(client, monkeypatch, kind, status):
    monkeypatch.setattr(main, "generate_json", fake_generate(error=GeminiError(kind, "secret detail https://x?key=abc")))
    response = client.post("/api/v1/dtc/explain", json={"code": "P0401"})
    assert response.status_code == status
    assert "secret" not in response.text
    assert "key=" not in response.text


def test_explain_rejects_nonsense_from_the_model(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate({"severity": "extreme"}))
    response = client.post("/api/v1/dtc/explain", json={"code": "P0401"})
    assert response.status_code == 502
    assert response.json()["error"]["code"] == "ai_bad_response"


def test_explain_passes_vehicle_context_to_the_prompt(client, monkeypatch):
    seen = {}

    async def capture(settings, system_prompt, user_prompt, schema):
        seen["prompt"] = user_prompt
        return GOOD_OUTPUT

    monkeypatch.setattr(main, "generate_json", capture)
    response = client.post(
        "/api/v1/dtc/explain",
        json={"code": "P0401", "vehicle": {"make": "Renault", "model": "Grand Espace", "year": 2010}},
    )
    assert response.status_code == 200
    assert response.json()["vehicle_label"] == "Renault Grand Espace 2010"
    assert "Renault Grand Espace 2010" in seen["prompt"]


def test_explain_without_vehicle_stays_compatible(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    response = client.post("/api/v1/dtc/explain", json={"code": "P0401"})
    assert response.status_code == 200
    assert response.json()["vehicle_label"] is None


def test_explain_rejects_impossible_year(client):
    response = client.post("/api/v1/dtc/explain", json={"code": "P0401", "vehicle": {"year": 1800}})
    assert response.status_code == 422
    assert "1980" in response.json()["error"]["message"]


# ---- lab 6: grounding, readings, honest "no usable result" -------------------------------------


def test_explain_reports_catalog_grounding(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    body = client.post("/api/v1/dtc/explain", json={"code": "P0401"}).json()
    assert body["status"] == "ok"
    assert body["grounding"]["catalog_match"] is True
    assert body["grounding"]["catalog_title"].startswith("Недостатня витрата")


def test_explain_baseline_mode_has_no_grounding(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    body = client.post("/api/v1/dtc/explain", json={"code": "P0401", "use_catalog": False}).json()
    assert body["grounding"]["catalog_match"] is False


def test_explain_passes_readings_to_the_prompt(client, monkeypatch):
    seen = {}

    async def capture(settings, system_prompt, user_prompt, schema):
        seen["prompt"] = user_prompt
        return GOOD_OUTPUT

    monkeypatch.setattr(main, "generate_json", capture)
    response = client.post(
        "/api/v1/dtc/explain",
        json={"code": "P0128", "readings": [{"name": "Температура ОР", "value": 62, "unit": "°C"}]},
    )
    assert response.status_code == 200
    assert response.json()["grounding"]["readings_used"] == 1
    assert "Температура ОР = 62 °C" in seen["prompt"]


def test_explain_accepts_the_longest_catalog_reading_name(client, monkeypatch):
    # PidCatalog has names up to 53 characters; the dashboard sends them as they are.
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    name = "Тиск у паливній рампі (дизель / безпосередній впорск)"
    response = client.post("/api/v1/dtc/explain", json={"code": "P0087", "readings": [{"name": name, "value": 310}]})
    assert response.status_code == 200
    assert response.json()["grounding"]["readings_used"] == 1


def test_unknown_manufacturer_code_is_insufficient_data(client, monkeypatch):
    monkeypatch.setattr(main, "generate_json", fake_generate(GOOD_OUTPUT))
    body = client.post("/api/v1/dtc/explain", json={"code": "P1234"}).json()
    assert body["status"] == "insufficient_data"


@pytest.mark.parametrize(
    "readings",
    [
        [{"name": "x", "value": "abc"}],
        [{"name": "", "value": 1}],
        [{"name": "x" * 81, "value": 1}],
        [{"name": f"p{i}", "value": i} for i in range(13)],
    ],
)
def test_explain_rejects_bad_readings(client, readings):
    response = client.post("/api/v1/dtc/explain", json={"code": "P0401", "readings": readings})
    assert response.status_code == 422
    assert response.json()["error"]["code"] == "invalid_input"
