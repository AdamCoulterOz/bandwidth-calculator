# Timing database generator

`generate_timing_database.py` regenerates
`BandwidthCalculator/BandwidthTimingDatabase.g.cs` from the canonical data in
`timing_database.json`. It needs Python 3 and the standard library only; it
does not use the network or any third-party package. See
[Interpreter support](#interpreter-support) for the version requirements.

Do not edit the `.g.cs` file by hand. Change the JSON, regenerate, and check.

## Usage

Run these from the repository root:

```sh
# Verify the checked-in C# file is byte-identical to the generated output (writes nothing)
python3 -B tools/timing/generate_timing_database.py --check

# Regenerate the checked-in C# file
python3 -B tools/timing/generate_timing_database.py

# Use other paths, for example for offline experiments
python3 -B tools/timing/generate_timing_database.py --data path/to/data.json --output path/to/out.g.cs [--check]

# Run the generator's unit tests
python3 -B -m unittest discover -s tools/timing -p 'test_*.py' -v
```

Exit status:

| Code | Meaning |
| ---- | ------- |
| 0 | Output written, unchanged, or (with `--check`) up to date |
| 1 | `--check` found the output missing or different; the first differing line is reported |
| 2 | Input data rejected, a file could not be read or written, or the arguments are invalid |

If the data is rejected, nothing is written. Each problem is reported with its
location, such as `cta.rows[4] (VIC 5) column 'verticalBlank': ...`.

## Continuous integration

`.github/workflows/deploy-pages.yml` runs two steps immediately after checkout,
from the repository root and before any .NET, package authentication or
deployment work. The first step runs the first two commands below and the
second step runs the unit tests:

```sh
python3 --version
python3 -B tools/timing/generate_timing_database.py --check
python3 -B -m unittest discover -s tools/timing -p 'test_*.py' -v
```

If either step exits non-zero (drift, rejected data, or a failing test), the job
stops and nothing is published. The steps use the hosted runner's preinstalled
`python3`. They do not install Python, download packages, or use the network.
The first step prints `python3 --version`, so each run's job log will record
the interpreter that run used.

## Interpreter support

- **Syntax and API floor: Python 3.7.** The generator and tests use
  `from __future__ import annotations` and `dataclasses`, both added in 3.7.
  Nothing else in them needs a later version. The one 3.11 API they touch,
  `sys.get_int_max_str_digits`, is looked up with a fallback, and its test is
  skipped where it is unavailable.
- **The 3.7 floor is not tested.** Neither CI nor the documented local workflow
  runs an old interpreter. When this tooling was added, `--check` and the unit
  tests had been run only locally, on Python 3.15.2; the workflow steps above
  had not yet run on a hosted runner. Once they do, the runner's `python3`
  version appears in each run's log. Treat any version that has not actually
  run these commands, including 3.7, as unverified.

## Provenance

**This data is a recovered transcription, not an authoritative standards source.**

- `timing_database.json` was transcribed from the existing generated file
  `BandwidthCalculator/BandwidthTimingDatabase.g.cs` at commit
  `fd6e229e67e207941cae2946e07de63fda5bf14d`. The generator and inputs that
  originally produced that file are not in the repository, and this tool does
  not recreate their provenance.
- The transcription aims only to reproduce that baseline byte for byte. Every
  tuple, identifier, row order and numeric spelling is taken from the baseline
  as it stands, including rows that look like duplicates (for example, CTA VIC
  pairs that differ only in picture aspect ratio).
- Standard names and versions linked to this table elsewhere in the
  repository, such as "VESA DMT 1.0 Revision 13" and "CTA-861 VICs 1-127 and
  193-219", along with the C# comment about later DMT additions, are
  **inherited, unverified assertions**. No standards documents were consulted
  for this transcription.
- **Verification against the published VESA DMT and CTA-861 documents is
  still outstanding.** The JSON records this as
  `provenance.standardsVerification: "outstanding"`. Once someone checks the
  rows against those sources, record the documents and revisions they used.

## Data format

`timing_database.json` (`schema: "bandwidth-calculator.timing-database"`,
`schemaVersion: 1`) has these top-level keys, and only these keys:

- `provenance`: `status`, `baselineCommit` (a full 40-character hash),
  `baselinePath`, `standardsVerification`, `note`. None of these are emitted.
- `dmt`: `columns`, `rowCount`, `idRange` (`["0x01", "0x58"]`), and `rows` in
  VESA DMT table order, which is the order of the generated `DmtTimings` and
  `DmtTimingIds` arrays. The first cell of each row is its DMT ID.
- `cta`: `columns`, `rowCount`, `vicRanges` (`[[1, 127], [193, 219]]`), and
  `rows` in array order. The first cell of each row is its VIC.

After the identifier, each row's cells follow the C# constructor argument
order, so a data row can be compared with its generated line by eye. Every cell
is a JSON **string** token. That keeps decimal literals lossless: the generator
copies tokens through without converting them to floating point. Structural
metadata (`rowCount`, `vicRanges`, `schemaVersion`) uses JSON integers.

### Literal spelling rules

The generator owns only the fixed scaffolding: namespace, class, comment,
indentation, eight DMT IDs per line, trailing commas, LF line endings, UTF-8
without BOM, and a single trailing newline. It also applies these
per-column spelling rules:

| Column | Token grammar | Emitted as |
| ------ | ------------- | ---------- |
| `id` (DMT) | `0x` + two uppercase hex digits, not `0x00` | as written, e.g. `0x0A` |
| `vic`, `horizontalActive`, `verticalActive`, `horizontalBlank`, `horizontalTotal`, `verticalTotal` | unsigned integer, no leading zeros, at most Int32 max | as written |
| `verticalFrequencyHz`, `pixelClockMhz` | canonical unsigned decimal | token + `d`, e.g. `59.94d`, `0d` |
| `verticalBlank` | canonical unsigned decimal; a whole-number token must be at most UInt64 max | as written, e.g. `45`, `22.5` |
| `interlaced` | `true` or `false` | as written |
| `kind` (DMT) | a `DmtTimingKind` member name | `DmtTimingKind.<token>` |

A canonical decimal has no sign, exponent, leading zeros, trailing fractional
zeros or whitespace, so each value has exactly one accepted spelling. The
generator rejects spellings such as `85.0`, `085`, `1e3`, `NaN` and `Infinity`;
it never rewrites them. If a future literal needs a spelling these rules cannot
express, extend the schema deliberately.

`verticalBlank` is emitted without a suffix, so a whole-number token such as
`45` becomes a C# integer literal. C# rejects an integer literal above
UInt64 max (`18446744073709551615`) with CS1021, even when the target is a
`double`, so the generator rejects such tokens. This limit comes from C#
literal syntax, not from any timing rule. Fractional tokens such as `22.5` are
real literals, and the `d`-suffixed columns are double literals, so they are
bounded only by the finite-double rule.

`GetCtaTimingId` is derived from `vicRanges`: `index < len(first) ? index +
first.start : index + (second.start - len(first))`, which gives
`index < 127 ? index + 1 : index + 66`.

## Validation

The generator rejects input with any of these problems:

- Invalid UTF-8, a BOM, malformed JSON, duplicate JSON keys, or bare
  `NaN`/`Infinity` constants.
- JSON the interpreter cannot decode or validate within its own limits, such
  as a bare integer longer than Python's integer string conversion limit or
  nesting deeper than its recursion limit. These are reported as rejected data
  (exit status 2); the generator does not raise those limits.
- Missing or unknown keys, the wrong `schema`/`schemaVersion`, or `columns`
  that differ from the expected list and order.
- Rows that are not arrays, have the wrong width, or contain non-string cells.
- Malformed or non-finite numeric tokens, integers above Int32 max, decimals
  that are not finite (or that underflow to zero) as a C# double, whole-number
  `verticalBlank` tokens above UInt64 max (they would be invalid bare C#
  integer literals), and unknown booleans or DMT kinds.
- Values of zero or less in active size, refresh rate, CTA timing columns and
  Direct DMT detail columns, and any non-`0` placeholder in the detail columns
  of derived DMT kinds (`Cvt`, `CvtReducedBlanking`, `CvtReducedBlankingV2`,
  `Cta861`).
- A `rowCount` that disagrees with the actual rows, the span of `idRange`, or
  the coverage of `vicRanges`.
- Duplicate DMT IDs or VICs, IDs missing from the declared range, or IDs
  outside it.
- Anything other than exactly two ascending, non-overlapping `vicRanges`, or
  any CTA row whose VIC differs from what `GetCtaTimingId` would return for its
  index.

The generator does **not** check timing arithmetic, such as active plus blank
equalling total, or pixel clock against totals and refresh. The baseline mixes
conventions here (CTA interlaced rows store per-field vertical blanking), so
those checks belong with the standards verification described above.

## Updating the data

1. Edit `timing_database.json`, citing the authoritative source for the change.
2. Run the generator, then `--check` and the unit tests.
3. Run the .NET test suite (`dotnet test BandwidthCalculator.slnx -c Release`).
4. Review the `.g.cs` diff. It should contain only the intended rows.

Some unit tests pin the current baseline on purpose: row counts, `idRange`
and `vicRanges`, specific row indexes and IDs, generated line numbers in the
drift tests, and the `provenance` fields. A correct data change can therefore
fail them. Update those expectations deliberately, in the same change, only
after the new data has been verified independently against the cited
standards. Never edit them just to make a failing run pass.
