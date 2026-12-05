"""FastAPI entry point. Run: uvicorn app.main:app --host 0.0.0.0 --port 8000 --env-file .env"""

from __future__ import annotations

import logging
import time
import uuid

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from . import __version__
from .config import load_settings
from .dtc import is_manufacturer_specific, system_of
from .explain import (
    DISCLAIMER,
    RESPONSE_SCHEMA,
    SYSTEM_PROMPT,
    InvalidModelOutputError,
    build_user_prompt,
    parse_explanation,
    vehicle_label,
)
from .gemini import GeminiError, generate_json
from .schemas import ErrorResponse, ExplainRequest, ExplainResponse, HealthResponse

logger = logging.getLogger("cardoc")
logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")

settings = load_settings()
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
    message = str(first.get("msg", "Некоректні дані запиту.")).removeprefix("Value error, ")
    if kind == "missing":
        message = "Обов'язкове поле відсутнє: " + ".".join(str(p) for p in first.get("loc", ())[1:])
    elif kind == "json_invalid":
        message = "Тіло запиту не є коректним JSON."
    elif kind.startswith("string_too_long"):
        message = "Значення занадто довге."
    elif kind in ("greater_than_equal", "less_than_equal"):
        message = "Рік випуску має бути між 1980 і 2035."
    elif kind in ("int_parsing", "int_type"):
        message = "Рік випуску має бути цілим числом."
    elif kind in ("string_type", "model_attributes_type", "dict_type"):
        message = "Неправильний тип даних у запиті."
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
    )


@app.post(
    "/api/v1/dtc/explain",
    response_model=ExplainResponse,
    responses={422: {"model": ErrorResponse}, 502: {"model": ErrorResponse}, 503: {"model": ErrorResponse}, 504: {"model": ErrorResponse}},
)
async def explain(body: ExplainRequest, request: Request):
    request_id = _request_id(request)
    started = time.perf_counter()

    vehicle = body.vehicle.model_dump() if body.vehicle else None

    try:
        raw = await generate_json(settings, SYSTEM_PROMPT, build_user_prompt(body.code, vehicle), RESPONSE_SCHEMA)
        explanation = parse_explanation(raw)
    except GeminiError as exc:
        status, code, message = _GEMINI_ERRORS[exc.kind]
        logger.warning("Gemini failure kind=%s detail=%s request_id=%s", exc.kind, exc, request_id)
        return _error(status, code, message, request_id)
    except InvalidModelOutputError as exc:
        logger.warning("Invalid model output: %s request_id=%s", exc, request_id)
        status, code, message = _GEMINI_ERRORS["bad_response"]
        return _error(status, code, message, request_id)

    latency_ms = int((time.perf_counter() - started) * 1000)
    logger.info("explain code=%s severity=%s latency_ms=%d request_id=%s", body.code, explanation["severity"], latency_ms, request_id)

    return ExplainResponse(
        request_id=request_id,
        code=body.code,
        system=system_of(body.code),
        manufacturer_specific=is_manufacturer_specific(body.code),
        vehicle_label=vehicle_label(vehicle),
        model=settings.gemini_model,
        latency_ms=latency_ms,
        disclaimer=DISCLAIMER,
        **explanation,
    )
