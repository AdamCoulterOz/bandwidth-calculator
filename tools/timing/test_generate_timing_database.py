"""Offline unittest suite for generate_timing_database.py (standard library only).

Run from the repository root:

    python3 -B -m unittest discover -s tools/timing -p 'test_*.py' -v
"""

from __future__ import annotations

import contextlib
import copy
import io
import json
import re
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

import generate_timing_database as gen  # noqa: E402

REPOSITORY_ROOT = HERE.parent.parent
DATA_PATH = HERE / "timing_database.json"
GENERATED_PATH = REPOSITORY_ROOT / "BandwidthCalculator" / "BandwidthTimingDatabase.g.cs"
MODELS_PATH = REPOSITORY_ROOT / "BandwidthCalculator" / "Models.cs"
BASELINE_COMMIT = "fd6e229e67e207941cae2946e07de63fda5bf14d"


def canonical_document() -> dict:
    return json.loads(DATA_PATH.read_text(encoding="utf-8"))


def minimal_document() -> dict:
    """A small valid document independent of the canonical rows."""
    document = canonical_document()
    document["dmt"]["idRange"] = ["0x01", "0x02"]
    document["dmt"]["rowCount"] = 2
    document["dmt"]["rows"] = [
        ["0x02", "640", "480", "60", "false", "Direct", "25.175", "144", "800", "29", "525"],
        ["0x01", "800", "600", "120", "false", "CvtReducedBlanking", "0", "0", "0", "0", "0"],
    ]
    document["cta"]["vicRanges"] = [[1, 2], [5, 5]]
    document["cta"]["rowCount"] = 3
    document["cta"]["rows"] = [
        ["1", "640", "480", "59.94", "false", "160", "800", "45", "525", "25.175"],
        ["2", "1920", "1080", "60", "true", "280", "2200", "22.5", "1125", "74.25"],
        ["5", "1280", "720", "60", "false", "370", "1650", "30", "750", "74.25"],
    ]
    return document


class TempDirTestCase(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.addCleanup(self._temp.cleanup)
        self.temp = Path(self._temp.name)

    def run_cli(self, *args: str):
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            code = gen.main(list(args))
        return code, stdout.getvalue(), stderr.getvalue()

    def write_json(self, document: dict, name: str = "data.json") -> Path:
        path = self.temp / name
        path.write_text(json.dumps(document, indent=1), encoding="utf-8")
        return path


class CanonicalReproductionTests(unittest.TestCase):
    """Positive tests against the checked-in data and generated file."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.database = gen.load_database(DATA_PATH)
        cls.generated = gen.render_bytes(cls.database)

    def test_counts(self) -> None:
        self.assertEqual(len(self.database.dmt_rows), 88)
        self.assertEqual(len(self.database.cta_rows), 154)
        self.assertEqual(self.database.cta_vic_ranges, ((1, 127), (193, 219)))

    def test_generated_output_is_byte_identical_to_checked_in_file(self) -> None:
        existing = GENERATED_PATH.read_bytes()
        if existing != self.generated:
            self.fail(gen.describe_difference(self.generated, existing))

    def test_output_encoding_and_line_endings(self) -> None:
        self.generated.decode("ascii")
        self.assertNotIn(b"\r", self.generated)
        self.assertFalse(self.generated.startswith(b"\xef\xbb\xbf"))
        self.assertTrue(self.generated.endswith(b"}\n"))
        self.assertFalse(self.generated.endswith(b"\n\n"))
        for line in self.generated.split(b"\n"):
            self.assertEqual(line, line.rstrip(), "trailing whitespace")

    def test_rendering_is_deterministic_and_independent_of_key_order(self) -> None:
        document = canonical_document()
        reordered = json.loads(json.dumps(document, sort_keys=True))
        reversed_keys = {key: document[key] for key in reversed(list(document))}
        for variant in (document, reordered, reversed_keys):
            with self.subTest(keys=list(variant)):
                self.assertEqual(gen.render_bytes(gen.parse_database(variant)), self.generated)
        self.assertEqual(gen.render_bytes(gen.load_database(DATA_PATH)), self.generated)

    def test_every_tuple_and_mapping_matches_checked_in_source_independently(self) -> None:
        # Re-derive every tuple from the C# text with an independent parser so a
        # failure names the exact row rather than only a byte offset.
        text = GENERATED_PATH.read_text(encoding="utf-8")
        document = canonical_document()
        dmt_rows = document["dmt"]["rows"]
        cta_rows = document["cta"]["rows"]

        id_block = re.search(r"DmtTimingIds =\n    \[\n(.*?)\n    \];", text, re.S)
        self.assertIsNotNone(id_block)
        self.assertEqual(re.findall(r"0x[0-9A-F]{2}", id_block.group(1)), [row[0] for row in dmt_rows])

        dmt_source = re.findall(r"new DmtTiming\(([^)]*)\),", text)
        self.assertEqual(len(dmt_source), len(dmt_rows))
        for index, (arguments, row) in enumerate(zip(dmt_source, dmt_rows)):
            expected = [row[1], row[2], row[3] + "d", row[4], "DmtTimingKind." + row[5],
                        row[6] + "d", row[7], row[8], row[9], row[10]]
            self.assertEqual(arguments.split(", "), expected, f"DMT row {index} ({row[0]})")

        mapping = re.search(r"index < (\d+) \? index \+ (\d+) : index \+ (\d+);", text)
        self.assertIsNotNone(mapping)
        split, low_offset, high_offset = (int(group) for group in mapping.groups())
        cta_source = re.findall(r"new CeaTiming\(([^)]*)\),", text)
        self.assertEqual(len(cta_source), len(cta_rows))
        for index, (arguments, row) in enumerate(zip(cta_source, cta_rows)):
            vic = index + low_offset if index < split else index + high_offset
            self.assertEqual(str(vic), row[0], f"CTA mapping at index {index}")
            expected = [row[1], row[2], row[3] + "d", row[4], row[5], row[6], row[7], row[8], row[9] + "d"]
            self.assertEqual(arguments.split(", "), expected, f"CTA row {index} (VIC {row[0]})")

    def test_dmt_kinds_match_csharp_enum(self) -> None:
        models = MODELS_PATH.read_text(encoding="utf-8")
        block = re.search(r"internal enum DmtTimingKind\s*\{(.*?)\}", models, re.S)
        self.assertIsNotNone(block)
        self.assertEqual(tuple(re.findall(r"(\w+)\s*,", block.group(1))), gen.DMT_KINDS)

    def test_provenance_names_baseline(self) -> None:
        provenance = canonical_document()["provenance"]
        self.assertEqual(provenance["baselineCommit"], BASELINE_COMMIT)
        self.assertEqual(provenance["baselinePath"], "BandwidthCalculator/BandwidthTimingDatabase.g.cs")
        self.assertEqual(provenance["standardsVerification"], "outstanding")


class CtaIndexMappingTests(unittest.TestCase):
    ranges = ((1, 127), (193, 219))

    def test_boundaries(self) -> None:
        cases = {0: 1, 126: 127, 127: 193, 153: 219}
        for index, vic in cases.items():
            with self.subTest(index=index):
                self.assertEqual(gen.cta_timing_id(index, self.ranges), vic)
        for index in (-1, 154):
            with self.subTest(index=index):
                self.assertIsNone(gen.cta_timing_id(index, self.ranges))

    def test_canonical_mapping_line(self) -> None:
        text = gen.render_csharp(gen.load_database(DATA_PATH))
        self.assertIn("        index < 127 ? index + 1 : index + 66;\n", text)

    def test_mapping_is_derived_from_data(self) -> None:
        database = gen.parse_database(minimal_document())
        text = gen.render_csharp(database)
        self.assertIn("        index < 2 ? index + 1 : index + 3;\n", text)
        self.assertEqual([gen.cta_timing_id(i, database.cta_vic_ranges) for i in range(3)], [1, 2, 5])
        self.assertIn("        0x02, 0x01,\n", text)
        self.assertIn("new DmtTiming(640, 480, 60d, false, DmtTimingKind.Direct, 25.175d, 144, 800, 29, 525),", text)
        self.assertIn("new CeaTiming(1920, 1080, 60d, true, 280, 2200, 22.5, 1125, 74.25d),", text)


class RejectionTests(unittest.TestCase):
    """Malformed or inconsistent input must fail with a located message."""

    def setUp(self) -> None:
        self.document = canonical_document()

    def mutated(self, mutate) -> dict:
        document = copy.deepcopy(self.document)
        mutate(document)
        return document

    def assert_rejected(self, document, *fragments: str) -> str:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.parse_database(document)
        message = str(context.exception)
        for fragment in fragments:
            self.assertIn(fragment, message)
        return message

    def set_cell(self, table: str, row: int, column: str, value) -> dict:
        columns = gen.DMT_COLUMNS if table == "dmt" else gen.CTA_COLUMNS
        position = columns.index(column)

        def mutate(document):
            document[table]["rows"][row][position] = value

        return self.mutated(mutate)

    # Identifiers -----------------------------------------------------------

    def test_duplicate_dmt_id(self) -> None:
        document = self.set_cell("dmt", 1, "id", "0x01")
        self.assert_rejected(document, "duplicate DMT ID 0x01 at row indexes [0, 1]", "missing DMT ID(s)", "0x02")

    def test_missing_dmt_id(self) -> None:
        def mutate(document):
            del document["dmt"]["rows"][5]
            document["dmt"]["rowCount"] = 87

        self.assert_rejected(self.mutated(mutate), "missing DMT ID(s) in idRange 0x01..0x58: 0x06", "spans 88 IDs")

    def test_dmt_id_outside_range(self) -> None:
        self.assert_rejected(self.set_cell("dmt", 87, "id", "0x59"), "DMT ID 0x59 is outside idRange", "0x58")

    def test_malformed_dmt_ids(self) -> None:
        for token in ("0x0a", "0X0A", "0x1", "0x001", "1", "0x00", " 0x01"):
            with self.subTest(token=token):
                self.assert_rejected(self.set_cell("dmt", 0, "id", token), "dmt.rows[0] column 'id'")

    def test_duplicate_vic(self) -> None:
        self.assert_rejected(
            self.set_cell("cta", 2, "vic", "2"),
            "duplicate VIC 2 at row indexes [1, 2]",
            "missing VIC(s) in vicRanges: 3",
            "position 2 must carry VIC 3, found VIC 2",
        )

    def test_missing_vic_row(self) -> None:
        def mutate(document):
            del document["cta"]["rows"][50]
            document["cta"]["rowCount"] = 153

        self.assert_rejected(
            self.mutated(mutate),
            "missing VIC(s) in vicRanges: 51",
            "declares 153 rows but vicRanges cover 154 VICs",
            "position 50 must carry VIC 51, found VIC 52",
            "more)",
        )

    def test_vic_outside_ranges(self) -> None:
        self.assert_rejected(self.set_cell("cta", 153, "vic", "220"), "VIC 220 is outside vicRanges", "missing VIC(s) in vicRanges: 219")

    # Index mapping boundaries ---------------------------------------------

    def test_rows_swapped_across_mapping_boundary(self) -> None:
        def mutate(document):
            rows = document["cta"]["rows"]
            rows[126], rows[127] = rows[127], rows[126]

        self.assert_rejected(
            self.mutated(mutate),
            "position 126 must carry VIC 127, found VIC 193",
            "position 127 must carry VIC 193, found VIC 127",
        )

    def test_second_range_start_shifted(self) -> None:
        def mutate(document):
            document["cta"]["vicRanges"] = [[1, 127], [194, 220]]

        self.assert_rejected(self.mutated(mutate), "position 127 must carry VIC 194, found VIC 193", "VIC 193 is outside vicRanges")

    def test_first_range_end_shifted(self) -> None:
        def mutate(document):
            document["cta"]["vicRanges"] = [[1, 126], [193, 219]]

        self.assert_rejected(self.mutated(mutate), "vicRanges cover 153 VICs", "VIC 127 is outside vicRanges")

    def test_extra_row_beyond_ranges(self) -> None:
        def mutate(document):
            document["cta"]["rows"].append(["220"] + document["cta"]["rows"][-1][1:])

        self.assert_rejected(self.mutated(mutate), "position 154 (VIC 220) is beyond the 154 rows", "declares 154 rows but 'rows' contains 155")

    def test_invalid_vic_ranges(self) -> None:
        cases = {
            "three ranges": ([[1, 127], [193, 219], [220, 220]], "expected exactly 2"),
            "one range": ([[1, 154]], "expected exactly 2"),
            "overlap": ([[1, 127], [127, 153]], "ascending and non-overlapping"),
            "descending": ([[193, 219], [1, 127]], "ascending and non-overlapping"),
            "reversed bounds": ([[127, 1], [193, 219]], "first VIC 127 is greater than last VIC 1"),
            "zero start": ([[0, 126], [193, 219]], "outside the allowed range 1.."),
            "float bound": ([[1, 127.0], [193, 219]], "expected an integer, found number 127.0"),
            "boolean bound": ([[True, 127], [193, 219]], "expected an integer, found boolean"),
            "string bound": ([["1", 127], [193, 219]], "expected an integer, found string"),
            "not pairs": ([[1, 127, 3], [193, 219]], "expected [first, last] integers"),
        }
        for name, (ranges, fragment) in cases.items():
            with self.subTest(name):
                document = self.mutated(lambda d, r=ranges: d["cta"].__setitem__("vicRanges", r))
                self.assert_rejected(document, "cta.vicRanges", fragment)

    # Counts and widths -----------------------------------------------------

    def test_inconsistent_row_counts(self) -> None:
        self.assert_rejected(
            self.mutated(lambda d: d["dmt"].__setitem__("rowCount", 89)),
            "dmt.rowCount: declares 89 rows but 'rows' contains 88",
        )
        self.assert_rejected(
            self.mutated(lambda d: d["cta"].__setitem__("rowCount", 153)),
            "cta.rowCount: declares 153 rows but 'rows' contains 154",
        )
        self.assert_rejected(
            self.mutated(lambda d: d["dmt"].__setitem__("rowCount", True)),
            "dmt.rowCount: expected an integer, found boolean",
        )

    def test_row_widths(self) -> None:
        self.assert_rejected(
            self.mutated(lambda d: d["dmt"]["rows"][3].append("0")),
            "dmt.rows[3]: expected 11 cells",
            "found 12",
        )
        self.assert_rejected(
            self.mutated(lambda d: d["cta"]["rows"][7].pop()),
            "cta.rows[7]: expected 10 cells",
            "found 9",
        )
        self.assert_rejected(
            self.mutated(lambda d: d["cta"]["rows"].__setitem__(0, "1,640,480")),
            "cta.rows[0]: expected an array of 10 string tokens, found string",
        )

    def test_columns_must_match_schema(self) -> None:
        def mutate(document):
            columns = document["cta"]["columns"]
            columns[5], columns[6] = columns[6], columns[5]

        self.assert_rejected(self.mutated(mutate), "cta.columns: expected exactly")

    # Numeric tokens --------------------------------------------------------

    def test_malformed_decimal_tokens(self) -> None:
        for token in ("85.0", "085", "85.", ".5", "-60", "+60", "1e3", "6E1", " 60", "60 ", "", "6,0", "0x3C", "٦٠"):
            with self.subTest(token=token):
                self.assert_rejected(
                    self.set_cell("cta", 0, "verticalFrequencyHz", token),
                    "cta.rows[0] column 'verticalFrequencyHz'",
                    "malformed decimal token",
                )

    def test_malformed_integer_tokens(self) -> None:
        for token in ("640.0", "0640", "-640", "+640", "6.4e2", "640 ", "", "1_000"):
            with self.subTest(token=token):
                self.assert_rejected(
                    self.set_cell("dmt", 0, "horizontalActive", token),
                    "dmt.rows[0] column 'horizontalActive'",
                    "malformed integer token",
                )

    def test_non_finite_tokens(self) -> None:
        for token in ("NaN", "nan", "-NaN", "Infinity", "-Infinity", "inf", "+inf", "sNaN"):
            for table, column in (("cta", "pixelClockMhz"), ("dmt", "verticalTotal")):
                with self.subTest(token=token, column=column):
                    self.assert_rejected(self.set_cell(table, 0, column, token), "non-finite numeric token")

    def test_decimal_overflowing_double(self) -> None:
        self.assert_rejected(
            self.set_cell("cta", 0, "pixelClockMhz", "1" + "0" * 400),
            "not representable as a finite C# double",
        )

    def test_integer_overflowing_int32(self) -> None:
        self.assert_rejected(self.set_cell("cta", 0, "horizontalTotal", "2147483648"), "exceeds the C# Int32 maximum")
        self.assert_rejected(self.set_cell("cta", 0, "horizontalTotal", "9" * 5000), "exceeds the C# Int32 maximum")

    def test_non_string_cells(self) -> None:
        for value, kind in ((640, "number"), (640.5, "number"), (None, "null"), (False, "boolean"), (["640"], "array")):
            with self.subTest(value=value):
                self.assert_rejected(
                    self.set_cell("dmt", 0, "horizontalActive", value),
                    "must be a JSON string token so its spelling is preserved",
                    f"found {kind}",
                )

    def test_zero_and_underflow_where_positive_required(self) -> None:
        self.assert_rejected(self.set_cell("cta", 0, "verticalBlank", "0"), "column 'verticalBlank': value '0' must be greater than zero")
        self.assert_rejected(self.set_cell("cta", 0, "vic", "0"), "column 'vic': value '0' must be greater than zero")
        self.assert_rejected(self.set_cell("dmt", 0, "pixelClockMhz", "0"), "(DMT ID 0x01) column 'pixelClockMhz'")
        self.assert_rejected(self.set_cell("dmt", 0, "verticalFrequencyHz", "0." + "0" * 400 + "1"), "must be greater than zero")

    def test_derived_dmt_rows_require_zero_placeholders(self) -> None:
        self.assert_rejected(
            self.set_cell("dmt", 12, "pixelClockMhz", "40"),
            "dmt.rows[12] (DMT ID 0x0D) column 'pixelClockMhz': derived kind CvtReducedBlanking must carry the placeholder '0'",
        )

    def test_boolean_and_kind_tokens(self) -> None:
        for token in ("True", "FALSE", "0", "1", "yes"):
            with self.subTest(token=token):
                self.assert_rejected(self.set_cell("cta", 0, "interlaced", token), "malformed boolean token")
        for token in ("direct", "CvtReducedBlankingV3", "DmtTimingKind.Direct", ""):
            with self.subTest(token=token):
                self.assert_rejected(self.set_cell("dmt", 0, "kind", token), "unknown DMT timing kind")

    # Document schema -------------------------------------------------------

    def test_document_schema(self) -> None:
        self.assert_rejected([], "document: expected an object, found array")
        self.assert_rejected(self.mutated(lambda d: d.pop("cta")), "document: missing required key 'cta'")
        self.assert_rejected(self.mutated(lambda d: d.__setitem__("extra", 1)), "document: unknown key 'extra'")
        self.assert_rejected(self.mutated(lambda d: d.__setitem__("schema", "other")), "schema: expected")
        for version in (2, 1.0, True, "1"):
            with self.subTest(version=version):
                self.assert_rejected(self.mutated(lambda d, v=version: d.__setitem__("schemaVersion", v)), "schemaVersion: expected 1")
        self.assert_rejected(self.mutated(lambda d: d["dmt"].pop("idRange")), "dmt: missing required key 'idRange'")
        self.assert_rejected(self.mutated(lambda d: d["cta"].__setitem__("note", "x")), "cta: unknown key 'note'")
        self.assert_rejected(self.mutated(lambda d: d["dmt"].__setitem__("idRange", ["0x58", "0x01"])), "dmt.idRange: first ID 0x58 is greater than last ID 0x01")

    def test_provenance_schema(self) -> None:
        self.assert_rejected(self.mutated(lambda d: d["provenance"].pop("baselineCommit")), "provenance: missing required key 'baselineCommit'")
        self.assert_rejected(self.mutated(lambda d: d["provenance"].__setitem__("baselineCommit", "fd6e229")), "full 40-character lowercase commit hash")
        self.assert_rejected(self.mutated(lambda d: d["provenance"].__setitem__("note", "  ")), "provenance.note: expected a non-empty string")

    def test_multiple_problems_are_all_reported(self) -> None:
        def mutate(document):
            document["dmt"]["rows"][0][1] = "NaN"
            document["cta"]["rows"][0][3] = "60.0"

        message = self.assert_rejected(self.mutated(mutate), "2 problems:", "dmt.rows[0]", "cta.rows[0]")
        self.assertIn("non-finite", message)


class JsonLoadingTests(TempDirTestCase):
    def test_duplicate_json_keys(self) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{"schema": "a", "schema": "b"}')
        self.assertIn("duplicate key 'schema'", str(context.exception))

    def test_bare_non_finite_constants(self) -> None:
        for constant in ("NaN", "Infinity", "-Infinity"):
            with self.subTest(constant=constant):
                with self.assertRaises(gen.TimingDataError) as context:
                    gen.load_document_text(f'{{"rowCount": {constant}}}')
                self.assertIn("non-finite constant", str(context.exception))

    def test_invalid_json_reports_position(self) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{"schema": }')
        self.assertIn("invalid at line 1 column", str(context.exception))

    # TimingDataError and JSONDecodeError are ValueError subclasses; these exact
    # assertions fail if the generic ValueError handler ever rewraps them.

    def test_hook_errors_pass_through_unwrapped(self) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{"schema": "a", "schema": "b"}')
        self.assertEqual(context.exception.problems, ("JSON: duplicate key 'schema'",))
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{"rowCount": NaN}')
        self.assertEqual(context.exception.problems, ("JSON: non-finite constant 'NaN' is not allowed",))

    def test_syntax_error_keeps_position_and_reason(self) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{\n"schema": }')
        self.assertEqual(len(context.exception.problems), 1)
        self.assertRegex(context.exception.problems[0], r"^JSON: invalid at line 2 column \d+: Expecting value$")

    def test_unconvertible_number_is_rejected_as_data(self) -> None:
        error = ValueError("Exceeds the limit (4300 digits) for integer string conversion")
        with mock.patch.object(gen.json, "loads", side_effect=error):
            with self.assertRaises(gen.TimingDataError) as context:
                gen.load_document_text('{"rowCount": 1}')
        self.assertEqual(
            context.exception.problems,
            ("JSON: could not decode a value: Exceeds the limit (4300 digits) for integer string conversion",),
        )

    def test_integer_beyond_conversion_limit_is_rejected_as_data(self) -> None:
        # Exercises the real decoder with an input bounded by the interpreter's
        # own limit; the limit itself is read, never changed.
        limit = getattr(sys, "get_int_max_str_digits", lambda: 0)()
        if not 0 < limit <= 100_000:
            self.skipTest("interpreter has no small integer string conversion limit")
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_document_text('{"rowCount": ' + "1" * (limit + 1) + "}")
        self.assertEqual(len(context.exception.problems), 1)
        self.assertTrue(context.exception.problems[0].startswith("JSON: could not decode a value: "))

    def test_excessive_nesting_is_rejected_as_data(self) -> None:
        error = RecursionError("maximum recursion depth exceeded while decoding a JSON array from a unicode string")
        with mock.patch.object(gen.json, "loads", side_effect=error):
            with self.assertRaises(gen.TimingDataError) as context:
                gen.load_document_text("[[[]]]")
        self.assertEqual(context.exception.problems, ("JSON: nesting is too deep to decode",))

    def test_excessive_nesting_during_validation_is_rejected_as_data(self) -> None:
        with mock.patch.object(gen, "parse_database", side_effect=RecursionError("maximum recursion depth exceeded")):
            with self.assertRaises(gen.TimingDataError) as context:
                gen.load_database(DATA_PATH)
        self.assertEqual(context.exception.problems, ("document: nesting is too deep to validate",))

    def test_byte_order_mark_and_invalid_utf8_rejected(self) -> None:
        bom = self.temp / "bom.json"
        bom.write_bytes(b"\xef\xbb\xbf" + DATA_PATH.read_bytes())
        with self.assertRaises(gen.TimingDataError):
            gen.load_database(bom)
        latin = self.temp / "latin.json"
        latin.write_bytes(b'{"schema": "\xff"}')
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_database(latin)
        self.assertIn("not valid UTF-8", str(context.exception))

    def test_missing_data_file(self) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.load_database(self.temp / "absent.json")
        self.assertIn("cannot read data file", str(context.exception))


class CommandLineTests(TempDirTestCase):
    def copy_generated(self, transform=lambda data: data) -> Path:
        path = self.temp / "BandwidthTimingDatabase.g.cs"
        path.write_bytes(transform(GENERATED_PATH.read_bytes()))
        return path

    def test_default_check_passes_against_repository(self) -> None:
        code, stdout, stderr = self.run_cli("--check")
        self.assertEqual(code, gen.EXIT_OK, stderr)
        self.assertIn("up to date", stdout)

    def test_check_with_explicit_paths(self) -> None:
        output = self.copy_generated()
        code, _, stderr = self.run_cli("--check", "--data", str(DATA_PATH), "--output", str(output))
        self.assertEqual(code, gen.EXIT_OK, stderr)

    def test_write_reproduces_file_and_is_idempotent(self) -> None:
        output = self.temp / "out.g.cs"
        code, stdout, _ = self.run_cli("--data", str(DATA_PATH), "--output", str(output))
        self.assertEqual(code, gen.EXIT_OK)
        self.assertIn("wrote", stdout)
        self.assertEqual(output.read_bytes(), GENERATED_PATH.read_bytes())
        code, stdout, _ = self.run_cli("--data", str(DATA_PATH), "--output", str(output))
        self.assertEqual(code, gen.EXIT_OK)
        self.assertIn("unchanged", stdout)
        self.assertEqual(output.read_bytes(), GENERATED_PATH.read_bytes())

    def test_check_detects_drift(self) -> None:
        cases = {
            "numeric spelling": (lambda b: b.replace(b"25.175d, 144", b"25.1750d, 144", 1), "line 30"),
            "missing trailing newline": (lambda b: b[:-1], "line 274"),
            "extra trailing newline": (lambda b: b + b"\n", "extra content from line 275"),
            "CRLF line endings": (lambda b: b.replace(b"\n", b"\r\n"), "line 1"),
            "mapping offset": (lambda b: b.replace(b"index + 66;", b"index + 65;"), "line 23"),
            "id order": (lambda b: b.replace(b"0x55, 0x16", b"0x16, 0x55"), "line 11"),
        }
        for name, (transform, fragment) in cases.items():
            with self.subTest(name):
                output = self.copy_generated(transform)
                self.assertNotEqual(output.read_bytes(), GENERATED_PATH.read_bytes())
                code, _, stderr = self.run_cli("--check", "--output", str(output))
                self.assertEqual(code, gen.EXIT_DRIFT)
                self.assertIn("drift:", stderr)
                self.assertIn(fragment, stderr)
                # --check never rewrites the file.
                self.assertEqual(output.read_bytes(), transform(GENERATED_PATH.read_bytes()))

    def test_check_missing_output(self) -> None:
        code, _, stderr = self.run_cli("--check", "--output", str(self.temp / "absent.g.cs"))
        self.assertEqual(code, gen.EXIT_DRIFT)
        self.assertIn("does not exist", stderr)

    def test_invalid_data_fails_without_writing(self) -> None:
        document = canonical_document()
        document["cta"]["rows"][4][7] = "Infinity"
        data = self.write_json(document)
        output = self.temp / "out.g.cs"
        code, _, stderr = self.run_cli("--data", str(data), "--output", str(output))
        self.assertEqual(code, gen.EXIT_INVALID)
        self.assertIn("rejected timing data", stderr)
        self.assertIn("cta.rows[4] column 'verticalBlank': non-finite numeric token 'Infinity'", stderr)
        self.assertFalse(output.exists())

    def test_invalid_data_does_not_overwrite_existing_output(self) -> None:
        document = canonical_document()
        document["dmt"]["rows"][1][0] = "0x01"
        data = self.write_json(document)
        output = self.copy_generated()
        code, _, _ = self.run_cli("--data", str(data), "--output", str(output))
        self.assertEqual(code, gen.EXIT_INVALID)
        self.assertEqual(output.read_bytes(), GENERATED_PATH.read_bytes())

    def test_undecodable_data_exits_invalid_without_writing(self) -> None:
        cases = {
            "unconvertible number": (
                gen.json, "loads", ValueError("Exceeds the limit (4300 digits) for integer string conversion"),
                "JSON: could not decode a value",
            ),
            "nesting while decoding": (
                gen.json, "loads", RecursionError("maximum recursion depth exceeded"),
                "JSON: nesting is too deep to decode",
            ),
            "nesting while validating": (
                gen, "parse_database", RecursionError("maximum recursion depth exceeded"),
                "document: nesting is too deep to validate",
            ),
        }
        for name, (target, attribute, error, fragment) in cases.items():
            with self.subTest(name):
                absent = self.temp / "absent.g.cs"
                existing = self.copy_generated()
                for output in (absent, existing):
                    with mock.patch.object(target, attribute, side_effect=error):
                        code, stdout, stderr = self.run_cli("--data", str(DATA_PATH), "--output", str(output))
                    self.assertEqual(code, gen.EXIT_INVALID, stderr)
                    self.assertEqual(stdout, "")
                    self.assertIn("rejected timing data", stderr)
                    self.assertIn(fragment, stderr)
                self.assertFalse(absent.exists())
                self.assertEqual(existing.read_bytes(), GENERATED_PATH.read_bytes())

    def test_data_edit_changes_output(self) -> None:
        document = canonical_document()
        document["cta"]["rows"][0][9] = "25.2"
        data = self.write_json(document)
        output = self.copy_generated()
        code, _, stderr = self.run_cli("--check", "--data", str(data), "--output", str(output))
        self.assertEqual(code, gen.EXIT_DRIFT)
        self.assertIn("line 119", stderr)


class BareIntegerLiteralBoundaryTests(TempDirTestCase):
    """Bare (unsuffixed) whole-number C# literals must fit in UInt64.

    verticalBlank is emitted without a suffix, so a whole-number token is a C#
    integer literal. C# rejects one above UInt64.MaxValue with CS1021 even when
    the target is a double. Fractional tokens are real literals, and the
    `d`-suffixed columns are double literals, so neither is bounded by UInt64.
    """

    UINT64_MAX_TOKEN = "18446744073709551615"
    ABOVE_UINT64_TOKEN = "18446744073709551616"
    LONG_WHOLE_TOKEN = "9" * 300  # finite as a double, far above UInt64
    FRACTIONAL_ABOVE_UINT64_TOKEN = "18446744073709551616.5"

    # Baseline lines for canonical DMT row 0 (0x01, Direct) and CTA row 0 (VIC 1).
    DMT_ROW0_LINE = 27
    DMT_ROW0 = "        new DmtTiming(640, 350, {hz}, false, DmtTimingKind.Direct, {clock}, 192, 832, {vblank}, 445),"
    DMT_ROW0_BASELINE = {"hz": "85d", "clock": "31.5d", "vblank": "95"}
    CTA_ROW0_LINE = 119
    CTA_ROW0 = "        new CeaTiming(640, 480, {hz}, false, 160, 800, {vblank}, 525, {clock}),"
    CTA_ROW0_BASELINE = {"hz": "59.94d", "clock": "25.175d", "vblank": "45"}

    def test_boundary_constants(self) -> None:
        self.assertEqual(int(self.UINT64_MAX_TOKEN), 2 ** 64 - 1)
        self.assertEqual(int(self.ABOVE_UINT64_TOKEN), 2 ** 64)
        self.assertTrue(gen.math.isfinite(float(self.LONG_WHOLE_TOKEN)))

    # Helpers ---------------------------------------------------------------

    def with_cell(self, table: str, column: str, token: str) -> dict:
        document = canonical_document()
        columns = gen.DMT_COLUMNS if table == "dmt" else gen.CTA_COLUMNS
        document[table]["rows"][0][columns.index(column)] = token
        return document

    def expected_bytes(self, table: str, **changes: str) -> bytes:
        """Baseline bytes with only row 0 of `table` changed, after asserting that row's exact baseline line."""
        if table == "dmt":
            line_number, template, baseline = self.DMT_ROW0_LINE, self.DMT_ROW0, self.DMT_ROW0_BASELINE
        else:
            line_number, template, baseline = self.CTA_ROW0_LINE, self.CTA_ROW0, self.CTA_ROW0_BASELINE
        lines = GENERATED_PATH.read_bytes().split(b"\n")
        self.assertEqual(lines[line_number - 1].decode("ascii"), template.format(**baseline))
        lines[line_number - 1] = template.format(**dict(baseline, **changes)).encode("ascii")
        return b"\n".join(lines)

    def assert_renders(self, table: str, column: str, token: str, **changes: str) -> None:
        rendered = gen.render_bytes(gen.parse_database(self.with_cell(table, column, token)))
        expected = self.expected_bytes(table, **changes)
        if rendered != expected:
            self.fail(gen.describe_difference(rendered, expected))

    def assert_bare_whole_rejected(self, table: str, token: str) -> None:
        with self.assertRaises(gen.TimingDataError) as context:
            gen.parse_database(self.with_cell(table, "verticalBlank", token))
        problems = context.exception.problems
        self.assertEqual(len(problems), 1, problems)
        self.assertIn(f"{table}.rows[0]", problems[0])
        self.assertIn("column 'verticalBlank'", problems[0])
        self.assertIn("UInt64", problems[0])
        self.assertIn(self.UINT64_MAX_TOKEN, problems[0])

    # Positive controls (pass before and after the fix) ---------------------

    def test_vertical_blank_at_uint64_max_is_rendered_bare(self) -> None:
        for table in ("cta", "dmt"):
            with self.subTest(table=table):
                self.assert_renders(table, "verticalBlank", self.UINT64_MAX_TOKEN, vblank=self.UINT64_MAX_TOKEN)

    def test_fractional_vertical_blank_above_uint64_is_rendered_bare(self) -> None:
        token = self.FRACTIONAL_ABOVE_UINT64_TOKEN
        for table in ("cta", "dmt"):
            with self.subTest(table=table):
                self.assert_renders(table, "verticalBlank", token, vblank=token)

    def test_double_suffixed_columns_above_uint64_are_rendered_with_suffix(self) -> None:
        token = self.ABOVE_UINT64_TOKEN
        for table in ("cta", "dmt"):
            with self.subTest(table=table, column="verticalFrequencyHz"):
                self.assert_renders(table, "verticalFrequencyHz", token, hz=token + "d")
            with self.subTest(table=table, column="pixelClockMhz"):
                self.assert_renders(table, "pixelClockMhz", token, clock=token + "d")

    def test_cli_writes_vertical_blank_at_uint64_max(self) -> None:
        data = self.write_json(self.with_cell("cta", "verticalBlank", self.UINT64_MAX_TOKEN))
        output = self.temp / "out.g.cs"
        code, stdout, stderr = self.run_cli("--data", str(data), "--output", str(output))
        self.assertEqual(code, gen.EXIT_OK, stderr)
        self.assertIn("wrote", stdout)
        self.assertEqual(output.read_bytes(), self.expected_bytes("cta", vblank=self.UINT64_MAX_TOKEN))

    # Regression: rejected (fail before the fix) ----------------------------

    def test_cta_vertical_blank_above_uint64_is_rejected(self) -> None:
        self.assert_bare_whole_rejected("cta", self.ABOVE_UINT64_TOKEN)

    def test_direct_dmt_vertical_blank_above_uint64_is_rejected(self) -> None:
        self.assert_bare_whole_rejected("dmt", self.ABOVE_UINT64_TOKEN)

    def test_long_whole_vertical_blank_is_rejected(self) -> None:
        for table in ("cta", "dmt"):
            with self.subTest(table=table):
                self.assert_bare_whole_rejected(table, self.LONG_WHOLE_TOKEN)

    def test_cli_rejects_vertical_blank_above_uint64_without_writing(self) -> None:
        data = self.write_json(self.with_cell("cta", "verticalBlank", self.ABOVE_UINT64_TOKEN))
        sentinel_bytes = b"// sentinel: must not be rewritten\n"
        for mode, extra in (("write", ()), ("check", ("--check",))):
            absent = self.temp / f"absent-{mode}.g.cs"
            sentinel = self.temp / f"sentinel-{mode}.g.cs"
            sentinel.write_bytes(sentinel_bytes)
            for output in (absent, sentinel):
                with self.subTest(mode=mode, output=output.name):
                    code, stdout, stderr = self.run_cli(*extra, "--data", str(data), "--output", str(output))
                    self.assertEqual(code, gen.EXIT_INVALID, stderr)
                    self.assertEqual(stdout, "")
                    self.assertIn("rejected timing data", stderr)
                    self.assertIn("cta.rows[0]", stderr)
                    self.assertIn("column 'verticalBlank'", stderr)
                    self.assertNotIn("Traceback", stderr)
                    self.assertNotIn("drift:", stderr)
            with self.subTest(mode=mode, check="outputs untouched"):
                self.assertFalse(absent.exists())
                self.assertEqual(sentinel.read_bytes(), sentinel_bytes)


if __name__ == "__main__":
    unittest.main()
