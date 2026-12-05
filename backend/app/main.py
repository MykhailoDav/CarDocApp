"""FastAPI entry point. Run: uvicorn app.main:app --host 0.0.0.0 --port 8000 --env-file .env"""

from __future__ import annotations

import logging
import time
import uuid

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from . import __version__
from .catalog import DtcCatalog
from .config import load_settings
from .explain import InvalidModelOutputError
from .gemini import GeminiError, generate_json
from .pipeline import explain_code
from .schemas import ErrorResponse, ExplainRequest, ExplainResponse, HealthResponse

logger = logging.getLogger("cardoc")
logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")

settings = load_settings()
catalog = DtcCatalog.load(settings.dtc_catalog_path)
app = FastAPI(title="CarDoc AI backend", version=__version__)

# What the phone shows for each failure. Never the exception text: that may contain URLs or keys.
_GEMINI_ERRORS = {
    "not_configured": (503, "ai_not_configured", "AI-сервіс не налаштований на сервері."),
    "unavailable": (503, "ai_unavailable", "AI-сервіс тимчасово недоступний. Спробуйте ще раз."),
    "timeout": (504, "ai_timeout", "AI-сервіс не відповів вчасно. Спробуйте ще раз."),
    "bad_response": (502, "ai_bad_response", "AI повернув відповідь, яку не вдалося розібрати."),
}


def _request_id(request: Request) -> str:
    return getattr(request.state, "request_id", "-")


def _error(status: int, code: str, message: str, request_id: str) -> JSONResponse:
    body = {"error": {"code": code, "message": message, "request_id": request_id}}
    return JSONResponse(status_code=status, content=body)


@app.middleware("http")
async def add_request_id(request: Request, call_next):
    request.state.request_id = uuid.uuid4().hex[:12]
    response = await call_next(request)
    response.headers["X-Request-ID"] = request.state.request_id
    return response


@app.exception_handler(RequestValidationError)
async def on_validation_error(request: Request, exc: RequestValidationError) -> JSONResponse:
    # Pydantic wraps our InvalidCodeError text into "Value error, <text>"; keep only our text.
    # Its own messages are English, so the common ones are replaced with Ukrainian.
    first = exc.errors()[0] if exc.errors() else {}
    kind = str(first.get("type", ""))
    location = [str(part) for part in first.get("loc", ())[1:]]
    message = str(first.get("msg", "Некоректні дані запиту.")).removeprefix("Value error, ")
    if kind == "missing":
        message = "Обов'язкове поле відсутнє: " + ".".join(location)
    elif kind == "json_invalid":
        message = "Тіло запиту не є коректним JSON."
    elif kind.startswith("string_too_long"):
        message = "Значення занадто довге: " + ".".join(location)
    elif kind == "too_long":
        message = "Забагато показників: не більше 12."
    elif kind in ("greater_than_equal", "less_than_equal"):
        message = "Рік випуску має бути між 1980 і 2035."
    elif kind in ("int_parsing", "int_type"):
        message = "Рік випуску має бути цілим числом."
    elif kind in ("float_parsing", "float_type", "finite_number"):
        message = "Значення показника має бути скінченним числом."
    elif kind in ("string_type", "model_attributes_type", "dict_type", "list_type", "bool_type", "string_too_short"):
        message = "Неправильний тип або порожнє значення: " + ".".join(location)
    return _error(422, "invalid_input", message, _request_id(request))


@app.exception_handler(Exception)
async def on_unexpected_error(request: Request, exc: Exception) -> JSONResponse:
    logger.exception("Unhandled error, request_id=%s", _request_id(request))
    return _error(500, "internal_error", "Внутрішня помилка сервера.", _request_id(request))


@app.get("/health", response_model=HealthResponse)
async def health() -> HealthResponse:
    return HealthResponse(
        status="ok",
        version=__version__,
        ai_configured=settings.ai_configured,
        model=settings.gemini_model,
        catalog_entries=len(catalog),
    )


@app.post(
    "/api/v1/dtc/explain",
    response_model=ExplainResponse,
    responses={422: {"model": ErrorResponse}, 502: {"model": ErrorResponse}, 503: {"model": ErrorResponse}, 504: {"model": ErrorResponse}},
)
async def explain(body: ExplainRequest, request: Request):
    request_id = _request_id(request)
    started = time.perf_counter()

    try:
        result = await explain_code(
            settings,
            catalog,
            generate_json,
            code=body.code,
            vehicle=body.vehicle.model_dump() if body.vehicle else None,
            readings=[reading.model_dump() for reading in body.readings] if body.readings else None,
            use_catalog=body.use_catalog,
        )
    except GeminiError as exc:
        status, code, message = _GEMINI_ERRORS[exc.kind]
        logger.warning("Gemini failure kind=%s detail=%s request_id=%s", exc.kind, exc, request_id)
        return _error(status, code, message, request_id)
    except InvalidModelOutputError as exc:
        logger.warning("Invalid model output: %s request_id=%s", exc, request_id)
        status, code, message = _GEMINI_ERRORS["bad_response"]
        return _error(status, code, message, request_id)

    latency_ms = int((time.perf_counter() - started) * 1000)
    logger.info(
        "explain code=%s status=%s severity=%s catalog=%s readings=%d latency_ms=%d request_id=%s",
        result["code"],
        result["status"],
        result["severity"],
        result["grounding"]["catalog_match"],
        result["grounding"]["readings_used"],
        latency_ms,
        request_id,
    )

    return ExplainResponse(request_id=request_id, latency_ms=latency_ms, **result)
