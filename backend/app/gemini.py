"""Minimal Gemini REST client: one generateContent call that must come back as JSON."""

from __future__ import annotations

import json
from typing import Any

import httpx

from .config import Settings


class GeminiError(Exception):
    """A failure the API layer turns into a controlled HTTP answer.

    kind is one of: "not_configured", "unavailable", "timeout", "bad_response".
    The message is for logs only and never reaches the phone.
    """

    def __init__(self, kind: str, message: str) -> None:
        super().__init__(message)
        self.kind = kind


def build_request_body(system_prompt: str, user_prompt: str, schema: dict[str, Any]) -> dict[str, Any]:
    return {
        "systemInstruction": {"parts": [{"text": system_prompt}]},
        "contents": [{"role": "user", "parts": [{"text": user_prompt}]}],
        "generationConfig": {
            "temperature": 0.2,
            "maxOutputTokens": 4096,
            "responseMimeType": "application/json",
            "responseJsonSchema": schema,
        },
    }


def extract_json(payload: Any) -> Any:
    """Pulls the JSON text out of a generateContent response and parses it."""
    try:
        candidate = payload["candidates"][0]
    except (KeyError, IndexError, TypeError) as exc:
        raise GeminiError("bad_response", "No candidates in Gemini response") from exc

    finish = candidate.get("finishReason", "STOP")
    if finish not in ("STOP", "FINISH_REASON_UNSPECIFIED"):
        raise GeminiError("bad_response", f"Gemini stopped with finishReason={finish}")

    parts = (candidate.get("content") or {}).get("parts") or []
    text = "".join(part.get("text", "") for part in parts if isinstance(part, dict) and not part.get("thought"))
    if not text.strip():
        raise GeminiError("bad_response", "Gemini returned an empty text part")

    try:
        return json.loads(text)
    except json.JSONDecodeError as exc:
        raise GeminiError("bad_response", "Gemini text is not valid JSON") from exc


async def generate_json(
    settings: Settings,
    system_prompt: str,
    user_prompt: str,
    schema: dict[str, Any],
) -> Any:
    if not settings.gemini_api_key:
        raise GeminiError("not_configured", "GEMINI_API_KEY is not set")

    url = f"{settings.gemini_base_url}/models/{settings.gemini_model}:generateContent"
    headers = {"x-goog-api-key": settings.gemini_api_key, "Content-Type": "application/json"}
    body = build_request_body(system_prompt, user_prompt, schema)

    try:
        async with httpx.AsyncClient(timeout=settings.gemini_timeout_s) as client:
            response = await client.post(url, headers=headers, json=body)
    except httpx.TimeoutException as exc:
        raise GeminiError("timeout", "Gemini did not answer in time") from exc
    except httpx.HTTPError as exc:
        raise GeminiError("unavailable", f"Gemini request failed: {type(exc).__name__}") from exc

    if response.status_code != 200:
        # The body may echo request details; only the status goes to the log.
        raise GeminiError("unavailable", f"Gemini answered HTTP {response.status_code}")

    try:
        payload = response.json()
    except ValueError as exc:
        raise GeminiError("bad_response", "Gemini response is not JSON") from exc

    return extract_json(payload)
