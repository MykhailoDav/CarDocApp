# CarDoc AI backend

FastAPI service that explains OBD-II trouble codes in plain Ukrainian. The Android app sends a code,
the backend asks Gemini for a structured explanation, checks it and returns JSON.

## Run

```bash
cd backend
python3 -m venv .venv
source .venv/bin/activate
pip install -r requirements-dev.txt

cp .env.example .env          # then put your GEMINI_API_KEY into .env
uvicorn app.main:app --host 0.0.0.0 --port 8000 --env-file .env
```

`--host 0.0.0.0` matters: with the default 127.0.0.1 a phone on the same Wi-Fi cannot reach the
laptop. Swagger UI: http://localhost:8000/docs

Without a key the service still starts; `/health` reports `"ai_configured": false` and explain
requests get a controlled `503 ai_not_configured`.

## Endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/health` | liveness, version, whether AI is configured |
| POST | `/api/v1/dtc/explain` | explanation of one trouble code, grounded in the CarDoc DTC catalog and optional live readings |

```bash
curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' -d '{"code":"P0401"}'
curl -s localhost:8000/api/v1/dtc/explain -H 'Content-Type: application/json' -d '{"code":"HELLO"}'   # 422
```

## Evaluation (lab 6, lab 7)

```bash
python eval/run_eval.py              # grounded version, all 13 control cases
python eval/run_eval.py --baseline   # same cases with use_catalog=false (lab 2-3 behaviour)
```

Results go to `eval/results/` as Markdown and CSV. The script checks what can be checked
mechanically; whether each explanation is right is judged by hand against the `criterion` column.

## Tests

```bash
pytest -q
```

The tests never call Gemini: the HTTP layer is tested with a fake `generate_json`.
