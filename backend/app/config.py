"""Configuration, read from environment variables only.

Nothing here has a secret default: without GEMINI_API_KEY the service still starts and answers
/health, but every explain request gets a controlled 503 instead of a stack trace.
"""

from __future__ import annotations

import os
from dataclasses import dataclass

DEFAULT_MODEL = "gemini-3.8-flash"
DEFAULT_BASE_URL = "https://generativelanguage.googleapis.com/v1beta"


@dataclass(frozen=True)
class Settings:
    gemini_api_key: str | None
    gemini_model: str
    gemini_timeout_s: float
    gemini_base_url: str

    @property
    def ai_configured(self) -> bool:
        return bool(self.gemini_api_key)


def load_settings() -> Settings:
    return Settings(
        gemini_api_key=os.getenv("GEMINI_API_KEY") or None,
        gemini_model=os.getenv("GEMINI_MODEL") or DEFAULT_MODEL,
        gemini_timeout_s=float(os.getenv("GEMINI_TIMEOUT_S") or "20"),
        gemini_base_url=(os.getenv("GEMINI_BASE_URL") or DEFAULT_BASE_URL).rstrip("/"),
    )
