#!/usr/bin/env python3
"""Generate BandwidthCalculator/BandwidthTimingDatabase.g.cs from canonical data.

Every timing tuple, DMT identifier and CTA VIC comes from the canonical JSON
document (``timing_database.json`` beside this script). This script owns only
the fixed C# scaffolding and the per-column literal spelling rules. It uses the
Python standard library only and performs no network access.

Usage (from the repository root):

    python3 -B tools/timing/generate_timing_database.py           # write output
    python3 -B tools/timing/generate_timing_database.py --check   # verify only
    python3 -B tools/timing/generate_timing_database.py --data PATH --output PATH

Exit status: 0 when the output was written or is already up to date, 1 when
``--check`` finds the output missing or different, 2 when the input data is
rejected or a file cannot be read or written.
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple

SCRIPT_DIR = Path(__file__).resolve().parent
REPOSITORY_ROOT = SCRIPT_DIR.parent.parent
DEFAULT_DATA_PATH = SCRIPT_DIR / "timing_database.json"
DEFAULT_OUTPUT_PATH = REPOSITORY_ROOT / "BandwidthCalculator" / "BandwidthTimingDatabase.g.cs"

SCHEMA_NAME = "bandwidth-calculator.timing-database"
SCHEMA_VERSION = 1

EXIT_OK = 0
EXIT_DRIFT = 1
EXIT_INVALID = 2

INT32_MAX = 2_147_483_647
UINT64_MAX = 18_446_744_073_709_551_615
DMT_IDS_PER_LINE = 8
MAX_REPORTED_ITEMS = 10

TOP_LEVEL_KEYS = ("schema", "schemaVersion", "provenance", "dmt", "cta")
PROVENANCE_KEYS = ("status", "baselineCommit", "baselinePath", "standardsVerification", "note")
DMT_TABLE_KEYS = ("columns", "rowCount", "idRange", "rows")
CTA_TABLE_KEYS = ("columns", "rowCount", "vicRanges", "rows")

# Mirrors the members of the internal C# enum DmtTimingKind, in declaration order.
DMT_KINDS = ("Direct", "Cvt", "CvtReducedBlanking", "CvtReducedBlankingV2", "Cta861")
DMT_DIRECT_KIND = "Direct"

# Cell order after the identifier matches the C# constructor argument order, so
# a data row reads in the same order as the generated source line.
DMT_COLUMNS = (
    "id",
    "horizontalActive",
    "verticalActive",
    "verticalFrequencyHz",
    "interlaced",
    "kind",
    "pixelClockMhz",
    "horizontalBlank",
    "horizontalTotal",
    "verticalBlank",
    "verticalTotal",
)
CTA_COLUMNS = (
    "vic",
    "horizontalActive",
    "verticalActive",
    "verticalFrequencyHz",
    "interlaced",
    "horizontalBlank",
    "horizontalTotal",
    "verticalBlank",
    "verticalTotal",
    "pixelClockMhz",
)

# Token grammar per column.
COLUMN_TYPES = {
    "id": "dmt-id",
    "vic": "integer",
    "horizontalActive": "integer",
    "verticalActive": "integer",
    "verticalFrequencyHz": "decimal",
    "interlaced": "boolean",
    "kind": "dmt-kind",
    "pixelClockMhz": "decimal",
    "horizontalBlank": "integer",
    "horizontalTotal": "integer",
    "verticalBlank": "decimal",
    "verticalTotal": "integer",
}

# C# literal spelling: these columns are emitted with a `d` suffix; every other
# numeric column (including the double-typed verticalBlank) is emitted bare,
# exactly as the baseline table spells them. A bare whole-number token in a
# decimal column is therefore a C# integer literal, which the compiler rejects
# (CS1021) above UInt64.MaxValue even when the target is a double; see
# _bare_literal_error.
DOUBLE_SUFFIX_COLUMNS = frozenset({"verticalFrequencyHz", "pixelClockMhz"})

# DMT rows whose timing is derived at run time (CVT formulas or a CTA row) carry
# the placeholder token "0" in these columns. Direct rows must be positive.
DMT_DETAIL_COLUMNS = ("pixelClockMhz", "horizontalBlank", "horizontalTotal", "verticalBlank", "verticalTotal")

_INTEGER_PATTERN = re.compile(r"0|[1-9][0-9]*")
_DECIMAL_PATTERN = re.compile(r"(?:0|[1-9][0-9]*)(?:\.[0-9]*[1-9])?")
_DMT_ID_PATTERN = re.compile(r"0x[0-9A-F]{2}")
_COMMIT_PATTERN = re.compile(r"[0-9a-f]{40}")
_NON_FINITE_WORDS = frozenset({"nan", "snan", "qnan", "inf", "infinity"})


class TimingDataError(ValueError):
    """Raised when canonical timing data is malformed or inconsistent."""

    def __init__(self, problems: Sequence[str]) -> None:
        self.problems: Tuple[str, ...] = tuple(problems)
        if len(self.problems) == 1:
            message = self.problems[0]
        else:
            message = f"{len(self.problems)} problems:\n" + "\n".join(f"  - {p}" for p in self.problems)
        super().__init__(message)


@dataclass(frozen=True)
class DmtRow:
    index: int
    timing_id: int
    tokens: Dict[str, str]


@dataclass(frozen=True)
class CtaRow:
    index: int
    vic: int
    tokens: Dict[str, str]


VicRanges = Tuple[Tuple[int, int], Tuple[int, int]]


@dataclass(frozen=True)
class TimingDatabase:
    dmt_rows: Tuple[DmtRow, ...]
    cta_rows: Tuple[CtaRow, ...]
    cta_vic_ranges: VicRanges


class _Problems:
    def __init__(self) -> None:
        self.items: List[str] = []

    def add(self, where: str, message: str) -> None:
        self.items.append(f"{where}: {message}")

    def raise_if_any(self) -> None:
        if self.items:
            raise TimingDataError(self.items)


# ---------------------------------------------------------------------------
# Loading


def load_document_text(text: str) -> Any:
    """Parse JSON strictly: no duplicate keys and no NaN/Infinity constants.

    Every decoding failure becomes a TimingDataError so the command line exits
    with the invalid-data status instead of a traceback. Besides syntax errors,
    the decoder can raise a plain ValueError (for example, an integer literal
    longer than the interpreter's integer string conversion limit) or a
    RecursionError (nesting deeper than the interpreter allows). The recursion
    limit and other interpreter settings are deliberately left unchanged.
    """

    def reject_constant(name: str) -> Any:
        raise TimingDataError([f"JSON: non-finite constant {name!r} is not allowed"])

    def unique_pairs(pairs: List[Tuple[str, Any]]) -> Dict[str, Any]:
        result: Dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                raise TimingDataError([f"JSON: duplicate key {key!r}"])
            result[key] = value
        return result

    # TimingDataError and JSONDecodeError are both ValueError subclasses, so the
    # order of these handlers matters: the hooks' own errors pass through
    # unchanged, syntax errors keep their position, and only then is any other
    # ValueError treated as an undecodable value.
    try:
        return json.loads(text, object_pairs_hook=unique_pairs, parse_constant=reject_constant)
    except TimingDataError:
        raise
    except json.JSONDecodeError as exc:
        raise TimingDataError([f"JSON: invalid at line {exc.lineno} column {exc.colno}: {exc.msg}"]) from None
    except ValueError as exc:
        raise TimingDataError([f"JSON: could not decode a value: {exc}"]) from None
    except RecursionError:
        raise TimingDataError(["JSON: nesting is too deep to decode"]) from None


def load_database(path: Path) -> TimingDatabase:
    try:
        raw = Path(path).read_bytes()
    except OSError as exc:
        raise TimingDataError([f"cannot read data file: {exc.strerror or exc}"]) from None
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise TimingDataError([f"data file is not valid UTF-8: {exc}"]) from None
    document = load_document_text(text)
    # Validation does not recurse, but formatting or comparing a deeply nested
    # value in a problem message can still exceed the interpreter's limit for
    # a document that the decoder only just accepted.
    try:
        return parse_database(document)
    except RecursionError:
        raise TimingDataError(["document: nesting is too deep to validate"]) from None


# ---------------------------------------------------------------------------
# Token validation


def _describe_type(value: Any) -> str:
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "boolean"
    if isinstance(value, (int, float)):
        return "number"
    if isinstance(value, str):
        return "string"
    if isinstance(value, list):
        return "array"
    if isinstance(value, dict):
        return "object"
    return type(value).__name__


def _shape_error(token: str, label: str, expectation: str) -> str:
    if token.strip().lstrip("+-").lower() in _NON_FINITE_WORDS:
        return f"non-finite numeric token {token!r} is not allowed"
    return f"malformed {label} token {token!r}; expected {expectation}"


def _parse_token(column_type: str, token: str) -> Tuple[Any, Optional[str]]:
    """Return (value, None) for a valid token or (None, message) otherwise."""
    if column_type == "integer":
        if _INTEGER_PATTERN.fullmatch(token) is None:
            return None, _shape_error(
                token, "integer", "an unsigned base-10 integer without sign, leading zeros, or whitespace"
            )
        if len(token) > len(str(INT32_MAX)) or int(token) > INT32_MAX:
            return None, f"integer token {token!r} exceeds the C# Int32 maximum {INT32_MAX}"
        return int(token), None
    if column_type == "decimal":
        if _DECIMAL_PATTERN.fullmatch(token) is None:
            return None, _shape_error(
                token,
                "decimal",
                "a canonical unsigned decimal (no sign, exponent, leading zeros, trailing fractional zeros, or whitespace)",
            )
        value = float(token)
        if not math.isfinite(value):
            return None, f"decimal token {token!r} is not representable as a finite C# double"
        return value, None
    if column_type == "boolean":
        if token not in ("true", "false"):
            return None, f"malformed boolean token {token!r}; expected 'true' or 'false'"
        return token == "true", None
    if column_type == "dmt-kind":
        if token not in DMT_KINDS:
            return None, f"unknown DMT timing kind {token!r}; expected one of {', '.join(DMT_KINDS)}"
        return token, None
    if column_type == "dmt-id":
        if _DMT_ID_PATTERN.fullmatch(token) is None:
            return None, f"malformed DMT ID token {token!r}; expected '0x' followed by two uppercase hexadecimal digits"
        value = int(token, 16)
        if value == 0:
            return None, "DMT ID 0x00 is not a valid identifier"
        return value, None
    raise AssertionError(f"unknown column type {column_type!r}")


def _bare_literal_error(column: str, token: str) -> Optional[str]:
    """Return a message if a valid token cannot be emitted bare as C# source.

    Only decimal columns emitted without a suffix are affected, and only for
    whole-number tokens: those become C# integer literals, which must fit in
    UInt64. Fractional tokens are real literals and are bounded only by the
    finite-double check in _parse_token. The length test runs first so an
    arbitrarily long token is never converted to an integer.
    """
    if COLUMN_TYPES[column] != "decimal" or column in DOUBLE_SUFFIX_COLUMNS or "." in token:
        return None
    if len(token) > len(str(UINT64_MAX)) or int(token) > UINT64_MAX:
        return (
            f"whole-number token {token!r} is emitted as a bare C# integer literal and exceeds "
            f"the C# UInt64 maximum {UINT64_MAX}"
        )
    return None


def _validate_row(
    problems: _Problems, where: str, row: Any, columns: Sequence[str]
) -> Optional[Tuple[Dict[str, str], Dict[str, Any]]]:
    if not isinstance(row, list):
        problems.add(where, f"expected an array of {len(columns)} string tokens, found {_describe_type(row)}")
        return None
    if len(row) != len(columns):
        problems.add(where, f"expected {len(columns)} cells ({', '.join(columns)}), found {len(row)}")
        return None
    tokens: Dict[str, str] = {}
    values: Dict[str, Any] = {}
    valid = True
    for column, token in zip(columns, row):
        cell_where = f"{where} column '{column}'"
        if not isinstance(token, str):
            problems.add(
                cell_where,
                f"must be a JSON string token so its spelling is preserved, found {_describe_type(token)} {token!r}",
            )
            valid = False
            continue
        value, error = _parse_token(COLUMN_TYPES[column], token)
        if error is None:
            error = _bare_literal_error(column, token)
        if error is not None:
            problems.add(cell_where, error)
            valid = False
            continue
        tokens[column] = token
        values[column] = value
    return (tokens, values) if valid else None


def _require_positive(problems: _Problems, where: str, column: str, token: str, value: Any) -> None:
    if value <= 0:
        problems.add(f"{where} column '{column}'", f"value {token!r} must be greater than zero")


# ---------------------------------------------------------------------------
# Structure validation


def _expect_object(problems: _Problems, where: str, value: Any, keys: Sequence[str]) -> Optional[Dict[str, Any]]:
    if not isinstance(value, dict):
        problems.add(where, f"expected an object, found {_describe_type(value)}")
        return None
    missing = [key for key in keys if key not in value]
    for key in missing:
        problems.add(where, f"missing required key '{key}'")
    for key in sorted(key for key in value if key not in keys):
        problems.add(where, f"unknown key '{key}'")
    return None if missing else value


def _expect_int(problems: _Problems, where: str, value: Any, minimum: int, maximum: int = INT32_MAX) -> Optional[int]:
    if isinstance(value, bool) or not isinstance(value, int):
        problems.add(where, f"expected an integer, found {_describe_type(value)} {value!r}")
        return None
    if not minimum <= value <= maximum:
        problems.add(where, f"integer {value} is outside the allowed range {minimum}..{maximum}")
        return None
    return value


def _check_columns(problems: _Problems, where: str, value: Any, expected: Sequence[str]) -> bool:
    if value != list(expected):
        problems.add(where, f"expected exactly {list(expected)}, found {value!r}")
        return False
    return True


def _summarize(values: Sequence[str]) -> str:
    shown = ", ".join(values[:MAX_REPORTED_ITEMS])
    if len(values) > MAX_REPORTED_ITEMS:
        shown += f" (and {len(values) - MAX_REPORTED_ITEMS} more)"
    return shown


def _validate_provenance(problems: _Problems, value: Any) -> None:
    provenance = _expect_object(problems, "provenance", value, PROVENANCE_KEYS)
    if provenance is None:
        return
    for key in PROVENANCE_KEYS:
        item = provenance[key]
        if not isinstance(item, str) or not item.strip():
            problems.add(f"provenance.{key}", f"expected a non-empty string, found {_describe_type(item)}")
    commit = provenance["baselineCommit"]
    if isinstance(commit, str) and _COMMIT_PATTERN.fullmatch(commit) is None:
        problems.add("provenance.baselineCommit", f"expected a full 40-character lowercase commit hash, found {commit!r}")


def _parse_dmt_id_range(problems: _Problems, value: Any) -> Optional[Tuple[int, int]]:
    where = "dmt.idRange"
    if not isinstance(value, list) or len(value) != 2:
        problems.add(where, f"expected [first, last] DMT ID tokens, found {value!r}")
        return None
    bounds: List[int] = []
    for position, token in enumerate(value):
        if not isinstance(token, str):
            problems.add(f"{where}[{position}]", f"expected a DMT ID string token, found {_describe_type(token)}")
            continue
        parsed, error = _parse_token("dmt-id", token)
        if error is not None:
            problems.add(f"{where}[{position}]", error)
            continue
        bounds.append(parsed)
    if len(bounds) != 2:
        return None
    if bounds[0] > bounds[1]:
        problems.add(where, f"first ID {value[0]} is greater than last ID {value[1]}")
        return None
    return bounds[0], bounds[1]


def _parse_dmt_table(problems: _Problems, value: Any) -> List[DmtRow]:
    table = _expect_object(problems, "dmt", value, DMT_TABLE_KEYS)
    if table is None:
        return []
    columns_ok = _check_columns(problems, "dmt.columns", table["columns"], DMT_COLUMNS)
    row_count = _expect_int(problems, "dmt.rowCount", table["rowCount"], minimum=1)
    id_range = _parse_dmt_id_range(problems, table["idRange"])
    raw_rows = table["rows"]
    if not isinstance(raw_rows, list):
        problems.add("dmt.rows", f"expected an array of rows, found {_describe_type(raw_rows)}")
        return []
    if not columns_ok:
        return []

    rows: List[DmtRow] = []
    for index, raw in enumerate(raw_rows):
        where = f"dmt.rows[{index}]"
        parsed = _validate_row(problems, where, raw, DMT_COLUMNS)
        if parsed is None:
            continue
        tokens, values = parsed
        where = f"{where} (DMT ID {tokens['id']})"
        for column in ("horizontalActive", "verticalActive", "verticalFrequencyHz"):
            _require_positive(problems, where, column, tokens[column], values[column])
        if tokens["kind"] == DMT_DIRECT_KIND:
            for column in DMT_DETAIL_COLUMNS:
                _require_positive(problems, where, column, tokens[column], values[column])
        else:
            for column in DMT_DETAIL_COLUMNS:
                if tokens[column] != "0":
                    problems.add(
                        f"{where} column '{column}'",
                        f"derived kind {tokens['kind']} must carry the placeholder '0', found {tokens[column]!r}",
                    )
        rows.append(DmtRow(index, values["id"], tokens))

    if row_count is not None and row_count != len(raw_rows):
        problems.add("dmt.rowCount", f"declares {row_count} rows but 'rows' contains {len(raw_rows)}")

    occurrences: Dict[int, List[int]] = {}
    for row in rows:
        occurrences.setdefault(row.timing_id, []).append(row.index)
    for timing_id, indexes in sorted(occurrences.items()):
        if len(indexes) > 1:
            problems.add("dmt.rows", f"duplicate DMT ID 0x{timing_id:02X} at row indexes {indexes}")

    if id_range is not None:
        low, high = id_range
        span = high - low + 1
        if row_count is not None and row_count != span:
            problems.add("dmt.rowCount", f"declares {row_count} rows but idRange 0x{low:02X}..0x{high:02X} spans {span} IDs")
        for timing_id, indexes in sorted(occurrences.items()):
            if not low <= timing_id <= high:
                problems.add(f"dmt.rows[{indexes[0]}]", f"DMT ID 0x{timing_id:02X} is outside idRange 0x{low:02X}..0x{high:02X}")
        if len(rows) == len(raw_rows):
            missing = [f"0x{i:02X}" for i in range(low, high + 1) if i not in occurrences]
            if missing:
                problems.add("dmt.rows", f"missing DMT ID(s) in idRange 0x{low:02X}..0x{high:02X}: {_summarize(missing)}")
    return rows


def _parse_vic_ranges(problems: _Problems, value: Any) -> Optional[VicRanges]:
    where = "cta.vicRanges"
    if not isinstance(value, list):
        problems.add(where, f"expected an array of [first, last] ranges, found {_describe_type(value)}")
        return None
    if len(value) != 2:
        problems.add(
            where,
            f"expected exactly 2 [first, last] ranges (GetCtaTimingId has two branches), found {len(value)}",
        )
        return None
    parsed: List[Tuple[int, int]] = []
    for position, item in enumerate(value):
        item_where = f"{where}[{position}]"
        if not isinstance(item, list) or len(item) != 2:
            problems.add(item_where, f"expected [first, last] integers, found {item!r}")
            continue
        first = _expect_int(problems, f"{item_where}[0]", item[0], minimum=1)
        last = _expect_int(problems, f"{item_where}[1]", item[1], minimum=1)
        if first is None or last is None:
            continue
        if first > last:
            problems.add(item_where, f"first VIC {first} is greater than last VIC {last}")
            continue
        parsed.append((first, last))
    if len(parsed) != 2:
        return None
    if parsed[1][0] <= parsed[0][1]:
        problems.add(where, f"ranges must be ascending and non-overlapping, found {parsed[0]} then {parsed[1]}")
        return None
    return parsed[0], parsed[1]


def cta_timing_id(index: int, ranges: VicRanges) -> Optional[int]:
    """Return the VIC for a CTA row index, matching the generated GetCtaTimingId.

    Returns None for indexes outside the rows covered by the declared ranges.
    """
    (first_start, first_end), (second_start, second_end) = ranges
    first_length = first_end - first_start + 1
    total = first_length + (second_end - second_start + 1)
    if not 0 <= index < total:
        return None
    return index + first_start if index < first_length else index + (second_start - first_length)


def _parse_cta_table(problems: _Problems, value: Any) -> Tuple[List[CtaRow], Optional[VicRanges]]:
    table = _expect_object(problems, "cta", value, CTA_TABLE_KEYS)
    if table is None:
        return [], None
    columns_ok = _check_columns(problems, "cta.columns", table["columns"], CTA_COLUMNS)
    row_count = _expect_int(problems, "cta.rowCount", table["rowCount"], minimum=1)
    ranges = _parse_vic_ranges(problems, table["vicRanges"])
    raw_rows = table["rows"]
    if not isinstance(raw_rows, list):
        problems.add("cta.rows", f"expected an array of rows, found {_describe_type(raw_rows)}")
        return [], ranges
    if not columns_ok:
        return [], ranges

    rows: List[CtaRow] = []
    for index, raw in enumerate(raw_rows):
        where = f"cta.rows[{index}]"
        parsed = _validate_row(problems, where, raw, CTA_COLUMNS)
        if parsed is None:
            continue
        tokens, values = parsed
        where = f"{where} (VIC {tokens['vic']})"
        for column in CTA_COLUMNS:
            if COLUMN_TYPES[column] in ("integer", "decimal"):
                _require_positive(problems, where, column, tokens[column], values[column])
        rows.append(CtaRow(index, values["vic"], tokens))

    if row_count is not None and row_count != len(raw_rows):
        problems.add("cta.rowCount", f"declares {row_count} rows but 'rows' contains {len(raw_rows)}")

    occurrences: Dict[int, List[int]] = {}
    for row in rows:
        occurrences.setdefault(row.vic, []).append(row.index)
    for vic, indexes in sorted(occurrences.items()):
        if len(indexes) > 1:
            problems.add("cta.rows", f"duplicate VIC {vic} at row indexes {indexes}")

    if ranges is not None:
        (first_start, first_end), (second_start, second_end) = ranges
        covered = (first_end - first_start + 1) + (second_end - second_start + 1)
        if row_count is not None and row_count != covered:
            problems.add("cta.rowCount", f"declares {row_count} rows but vicRanges cover {covered} VICs")

        def in_ranges(vic: int) -> bool:
            return first_start <= vic <= first_end or second_start <= vic <= second_end

        for vic, indexes in sorted(occurrences.items()):
            if not in_ranges(vic):
                problems.add(f"cta.rows[{indexes[0]}]", f"VIC {vic} is outside vicRanges {list(ranges)}")
        if len(rows) == len(raw_rows):
            missing = [
                str(vic)
                for start, end in ranges
                for vic in range(start, end + 1)
                if vic not in occurrences
            ]
            if missing:
                problems.add("cta.rows", f"missing VIC(s) in vicRanges: {_summarize(missing)}")
            mismatches: List[str] = []
            for row in rows:
                expected = cta_timing_id(row.index, ranges)
                if expected is None:
                    mismatches.append(f"position {row.index} (VIC {row.vic}) is beyond the {covered} rows covered by vicRanges")
                elif row.vic != expected:
                    mismatches.append(f"position {row.index} must carry VIC {expected}, found VIC {row.vic}")
            if mismatches:
                problems.add("cta.rows", f"rows do not follow the GetCtaTimingId index mapping: {_summarize(mismatches)}")
    return rows, ranges


def parse_database(document: Any) -> TimingDatabase:
    """Validate a decoded JSON document and return the timing database."""
    problems = _Problems()
    root = _expect_object(problems, "document", document, TOP_LEVEL_KEYS)
    if root is None:
        problems.raise_if_any()
        raise AssertionError("unreachable")

    if root["schema"] != SCHEMA_NAME:
        problems.add("schema", f"expected {SCHEMA_NAME!r}, found {root['schema']!r}")
    schema_version = root["schemaVersion"]
    if isinstance(schema_version, bool) or schema_version != SCHEMA_VERSION or not isinstance(schema_version, int):
        problems.add("schemaVersion", f"expected {SCHEMA_VERSION}, found {schema_version!r}")
    _validate_provenance(problems, root["provenance"])
    dmt_rows = _parse_dmt_table(problems, root["dmt"])
    cta_rows, ranges = _parse_cta_table(problems, root["cta"])

    problems.raise_if_any()
    assert ranges is not None
    return TimingDatabase(tuple(dmt_rows), tuple(cta_rows), ranges)


# ---------------------------------------------------------------------------
# Rendering


def _literal(column: str, token: str) -> str:
    return f"{token}d" if column in DOUBLE_SUFFIX_COLUMNS else token


def _render_dmt_row(row: DmtRow) -> str:
    arguments = []
    for column in DMT_COLUMNS[1:]:
        token = row.tokens[column]
        arguments.append(f"DmtTimingKind.{token}" if column == "kind" else _literal(column, token))
    return f"        new DmtTiming({', '.join(arguments)}),"


def _render_cta_row(row: CtaRow) -> str:
    arguments = [_literal(column, row.tokens[column]) for column in CTA_COLUMNS[1:]]
    return f"        new CeaTiming({', '.join(arguments)}),"


def render_csharp(database: TimingDatabase) -> str:
    """Render the C# source text (LF line endings, single trailing newline)."""
    lines: List[str] = [
        "namespace BandwidthCalculator;",
        "",
        "internal static class BandwidthTimingDatabase",
        "{",
        "    // The array remains in VESA DMT table order; this aligned list preserves the",
        "    // non-contiguous IDs used by later additions to the standard.",
        "    internal static readonly int[] DmtTimingIds =",
        "    [",
    ]
    ids = [row.tokens["id"] for row in database.dmt_rows]
    for start in range(0, len(ids), DMT_IDS_PER_LINE):
        lines.append("        " + ", ".join(ids[start:start + DMT_IDS_PER_LINE]) + ",")
    lines.append("    ];")
    lines.append("")

    (first_start, first_end), (second_start, _second_end) = database.cta_vic_ranges
    first_length = first_end - first_start + 1
    lines.append("    internal static int GetCtaTimingId(int index) =>")
    lines.append(f"        index < {first_length} ? index + {first_start} : index + {second_start - first_length};")
    lines.append("")

    lines.append("    internal static readonly DmtTiming[] DmtTimings =")
    lines.append("    [")
    lines.extend(_render_dmt_row(row) for row in database.dmt_rows)
    lines.append("    ];")
    lines.append("")

    lines.append("    internal static readonly CeaTiming[] CeaTimings =")
    lines.append("    [")
    lines.extend(_render_cta_row(row) for row in database.cta_rows)
    lines.append("    ];")
    lines.append("}")
    return "\n".join(lines) + "\n"


def render_bytes(database: TimingDatabase) -> bytes:
    return render_csharp(database).encode("utf-8")


def describe_difference(generated: bytes, existing: bytes) -> str:
    generated_lines = generated.splitlines(keepends=True)
    existing_lines = existing.splitlines(keepends=True)
    for number, (expected, actual) in enumerate(zip(generated_lines, existing_lines), start=1):
        if expected != actual:
            return f"first difference at line {number}:\n  generated: {expected!r}\n  existing:  {actual!r}"
    number = min(len(generated_lines), len(existing_lines)) + 1
    if len(generated_lines) > len(existing_lines):
        return f"existing file ends before line {number}; generated line {number}: {generated_lines[number - 1]!r}"
    if len(existing_lines) > len(generated_lines):
        return f"existing file has extra content from line {number}: {existing_lines[number - 1]!r}"
    return "files differ"


# ---------------------------------------------------------------------------
# Command line


def _check(output: Path, generated: bytes) -> int:
    try:
        existing = output.read_bytes()
    except FileNotFoundError:
        print(f"drift: {output} does not exist; run the generator without --check", file=sys.stderr)
        return EXIT_DRIFT
    except OSError as exc:
        print(f"error: cannot read {output}: {exc.strerror or exc}", file=sys.stderr)
        return EXIT_INVALID
    if existing == generated:
        print(f"up to date: {output}")
        return EXIT_OK
    print(f"drift: {output} does not match the generated output; {describe_difference(generated, existing)}", file=sys.stderr)
    return EXIT_DRIFT


def _write(output: Path, generated: bytes) -> int:
    try:
        if output.is_file() and output.read_bytes() == generated:
            print(f"unchanged: {output}")
            return EXIT_OK
        output.write_bytes(generated)
    except OSError as exc:
        print(f"error: cannot write {output}: {exc.strerror or exc}", file=sys.stderr)
        return EXIT_INVALID
    print(f"wrote: {output}")
    return EXIT_OK


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(
        description="Generate BandwidthTimingDatabase.g.cs from the canonical timing data.",
    )
    parser.add_argument("--data", type=Path, default=DEFAULT_DATA_PATH, help="canonical JSON input (default: %(default)s)")
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT_PATH, help="generated C# file (default: %(default)s)")
    parser.add_argument("--check", action="store_true", help="verify the output is byte-identical without writing it")
    args = parser.parse_args(argv)

    try:
        database = load_database(args.data)
    except TimingDataError as exc:
        print(f"error: rejected timing data {args.data}:\n{exc}", file=sys.stderr)
        return EXIT_INVALID

    generated = render_bytes(database)
    if args.check:
        return _check(args.output, generated)
    return _write(args.output, generated)


if __name__ == "__main__":
    sys.exit(main())
