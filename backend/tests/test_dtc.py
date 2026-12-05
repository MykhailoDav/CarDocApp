import pytest

from app.dtc import InvalidCodeError, is_manufacturer_specific, normalize_code, system_of


@pytest.mark.parametrize(
    ("raw", "expected"),
    [("P0401", "P0401"), (" p0401 ", "P0401"), ("P0-401", "P0401"), ("u0100", "U0100"), ("C0035", "C0035")],
)
def test_normalize_accepts_valid_codes(raw, expected):
    assert normalize_code(raw) == expected


@pytest.mark.parametrize("raw", ["", "   ", "P04", "P04011", "X0401", "P4401", "P0G01", "привіт"])
def test_normalize_rejects_malformed_codes(raw):
    with pytest.raises(InvalidCodeError):
        normalize_code(raw)


def test_normalize_rejects_none():
    with pytest.raises(InvalidCodeError):
        normalize_code(None)


def test_system_follows_first_letter():
    assert system_of("P0401") == "powertrain"
    assert system_of("C0035") == "chassis"
    assert system_of("B0001") == "body"
    assert system_of("U0100") == "network"


def test_manufacturer_specific_rule_matches_the_app():
    assert is_manufacturer_specific("P1234")
    assert is_manufacturer_specific("P3000")
    assert not is_manufacturer_specific("P0401")
    assert not is_manufacturer_specific("P2002")
    assert is_manufacturer_specific("B223D")
    assert is_manufacturer_specific("U2100")
    assert not is_manufacturer_specific("U0100")
