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


class ExplainRequest(BaseModel):
    code: str = Field(..., max_length=16, examples=["P0401"])
    vehicle: VehicleContext | None = None

    @field_validator("code")
    @classmethod
    def _normalize(cls, value: str) -> str:
        return normalize_code(value)


class ExplainResponse(BaseModel):
    request_id: str
    code: str
    system: Literal["powertrain", "chassis", "body", "network"]
    manufacturer_specific: bool
    title: str
    severity: Literal["low", "medium", "high", "critical"]
    drive_advice: Literal["ok", "caution", "stop"]
    vehicle_label: str | None = None
    summary: str
    possible_causes: list[str]
    recommended_actions: list[str]
    model: str
    latency_ms: int
    disclaimer: str


class HealthResponse(BaseModel):
    status: Literal["ok"]
    version: str
    ai_configured: bool
    model: str


class ErrorBody(BaseModel):
    code: str
    message: str
    request_id: str


class ErrorResponse(BaseModel):
    error: ErrorBody
