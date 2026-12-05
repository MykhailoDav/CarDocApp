"""HTTP contract of the API (Pydantic models). See docs/kb/api-contract.md."""

from __future__ import annotations

from typing import Literal

from pydantic import BaseModel, Field, field_validator

from .dtc import normalize_code


class VehicleContext(BaseModel):
    """What the app knows about the car the code was read from. Every field is optional."""

    make: str | None = Field(default=None, max_length=40, examples=["Renault"])
    model: str | None = Field(default=None, max_length=60, examples=["Grand Espace"])
    year: int | None = Field(default=None, ge=1980, le=2035, examples=[2010])


class ReadingIn(BaseModel):
    """One live engine value at the moment of the request (lab 6)."""

    # PidCatalog names reach 53 characters; 80 leaves headroom for new ones.
    name: str = Field(..., min_length=1, max_length=80, examples=["Температура охолоджувальної рідини"])
    value: float = Field(..., allow_inf_nan=False, examples=[62])
    unit: str = Field(default="", max_length=12, examples=["°C"])


class ExplainRequest(BaseModel):
    code: str = Field(..., max_length=16, examples=["P0401"])
    vehicle: VehicleContext | None = None
    readings: list[ReadingIn] | None = Field(default=None, max_length=12)
    # Evaluation switch: false reproduces the lab 2-3 behaviour (no catalog grounding) so both
    # versions can be compared on the same inputs. The app always leaves it at true.
    use_catalog: bool = True

    @field_validator("code")
    @classmethod
    def _normalize(cls, value: str) -> str:
        return normalize_code(value)


class Grounding(BaseModel):
    catalog_match: bool
    catalog_title: str | None
    readings_used: int


class ExplainResponse(BaseModel):
    request_id: str
    code: str
    system: Literal["powertrain", "chassis", "body", "network"]
    manufacturer_specific: bool
    status: Literal["ok", "insufficient_data"]
    title: str
    severity: Literal["low", "medium", "high", "critical"]
    drive_advice: Literal["ok", "caution", "stop"]
    vehicle_label: str | None = None
    summary: str
    possible_causes: list[str]
    recommended_actions: list[str]
    grounding: Grounding
    model: str
    latency_ms: int
    disclaimer: str


class HealthResponse(BaseModel):
    status: Literal["ok"]
    version: str
    ai_configured: bool
    model: str
    catalog_entries: int


class ErrorBody(BaseModel):
    code: str
    message: str
    request_id: str


class ErrorResponse(BaseModel):
    error: ErrorBody
