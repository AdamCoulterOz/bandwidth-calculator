using System.Reflection;
using Xunit.Abstractions;

namespace BandwidthCalculator.Tests;

// Differential tests for the private CTA-861 OVT helper
//   DisplayTimingCalculator.SmallestOvtHorizontalTotal(minimum, step, maximumOddFactor, maximum),
// which must return the least HT with minimum <= HT <= maximum, step | HT and odd(HT) <= maximumOddFactor,
// or 0 when there is none. odd(x) is x with every factor of two removed.
//
// Binding. The helper is reached by reflection, so production visibility is unchanged. The binding requires
// exactly one static method of that name returning long with four long parameters named as below, and fails
// with a descriptive message otherwise. All four parameters are long, so the names are what detect a reordering.
//
// Oracle. The oracle does not use the helper's power-of-two enumeration. It walks every integer HT upward from
// the minimum and tests HT % step and odd(HT) directly. For maximum = int.MaxValue a full walk is too long, so the
// walk stops at the witness W = step * 2^j, the least such value >= minimum. W is a multiple of step with
// odd(W) = odd(step). If odd(step) <= allowance, W is valid, so the least valid HT is at most W and the walk to W is
// exhaustive. Otherwise no HT of any size is valid: step | HT implies odd(step) | odd(HT), so
// odd(HT) >= odd(step) > allowance. Every case whose answer is e > 0 is also probed with maximum = e (must return e,
// the exact upper bound) and maximum = e - 1 (must return 0). Both follow from e being the first valid value on the walk.
//
// Why the helper is correct (reviewer's argument; the tests do not assume it). Write HT = step * m. Then
// odd(HT) = odd(step) * odd(m), so the conditions become first <= m <= last and odd(m) <= D, where
// first = ceil(minimum / step), last = floor(maximum / step), and D = floor(allowance / odd(step)). When
// odd(step) > allowance there is no solution. Every m is uniquely o * 2^j with o odd. For a fixed j, the least m >= first
// uses the least odd o >= ceil(first / 2^j); a larger o only enlarges m, so that j has a solution exactly when this o
// <= D and o * 2^j <= last. The answer m* = o* * 2^j* is visited unless the loop stopped earlier at some 2^j' >= first.
// But then m = 2^j' (o = 1 <= D) is valid, below 2^j* <= m* <= last, which contradicts minimality. The minimum over
// visited j is therefore m*. It is unique, so the helper has no tie order of its own. The row tie order (the
// earliest VT wins an equal raster) belongs to FindOvtTotals and is not tested here.
//
// Domain. These tests cover 1 <= minimum <= int.MaxValue, step >= 1, allowance >= 0 and 0 <= maximum <= int.MaxValue,
// which includes every call FindOvtTotals makes. They do not exercise a negative minimum (the helper then returns a
// negative multiple), step <= 0 (division by zero), or bounds near long.MaxValue (intermediate overflow); callers never
// pass those. Each test states a worst-case brute-force iteration count, asserts it as a budget, requires solutions,
// non-solutions and solutions beyond the first multiple of step, and reports its counts through the test output
// instead of thousands of xUnit rows. These tests cover the helper only. OvtSearchFeasibilityTests and the
// timing vectors remain the coverage for FindOvtTotals and for full OVT behaviour.
public sealed class OvtHorizontalSearchInvariantTests(ITestOutputHelper output)
{
    private const long IntMax = int.MaxValue;
    private const string TypeName = "BandwidthCalculator.DisplayTimingCalculator";
    private const string MethodName = "SmallestOvtHorizontalTotal";

    private static readonly string[] ExpectedParameterNames =
        ["minimumHorizontalTotal", "step", "maximumOddFactor", "maximumHorizontalTotal"];

    private static readonly Lazy<Func<long, long, long, long, long>> Helper = new(BindHelper);

    [Fact]
    public void Reflection_binds_the_private_helper_by_exact_signature()
    {
        Func<long, long, long, long, long> helper = Helper.Value;
        Assert.Equal(720L, helper(720, 16, 54, IntMax));
    }

    // Hand-checked values. The first five rows are the call shapes behind OvtSearchFeasibilityTests
    // (g = 16, HT0 = 720).
    [Theory]
    [InlineData(720L, 16L, 54L, IntMax, 720L)]                     // 1999 Hz granularity-only call: 720 = 2^4 * 45, 45 <= 54
    [InlineData(720L, 16L, 44L, IntMax, 736L)]                     // 720 fails (45 > 44); 736 = 2^5 * 23
    [InlineData(720L, 2000L, 54L, IntMax, 0L)]                     // 1999 Hz row 5966: lcm(16, 500) = 2000, odd 125 > 54
    [InlineData(720L, 400L, 53L, IntMax, 800L)]                    // 2001 Hz row 6035: lcm(16, 200) = 400; 800 = 2^5 * 25
    [InlineData(720L, 2000L, 53L, IntMax, 0L)]                     // 2001 Hz row 6036: lcm(16, 250) = 2000, odd 125 > 53
    [InlineData(768L, 16L, 3L, IntMax, 768L)]                      // 768 = 2^8 * 3
    [InlineData(721L, 16L, 1L, IntMax, 1024L)]                     // only powers of two qualify
    [InlineData(721L, 16L, 1L, 1024L, 1024L)]                      // exact upper bound
    [InlineData(721L, 16L, 1L, 1023L, 0L)]                         // one below it
    [InlineData(800L, 400L, 53L, 799L, 0L)]                        // upper bound below the minimum
    [InlineData(1L, 1L, 0L, 100L, 0L)]                             // zero allowance admits nothing
    [InlineData(1L, 1L, 1L, 1L, 1L)]
    [InlineData(1001L, 8L, 1L, IntMax, 1024L)]
    [InlineData(1001L, 8L, 3L, IntMax, 1024L)]                     // 3 * 2^k: 768 < 1001 < 1024 < 1536
    [InlineData(1001L, 8L, 125L, IntMax, 1008L)]                   // 1008 = 2^4 * 63
    [InlineData(1001L, 40L, 5L, IntMax, 1280L)]                    // 5 | HT forces odd(HT) = 5: 640 < 1001 <= 1280 = 2^8 * 5
    [InlineData(1L, 125L, 124L, IntMax, 0L)]
    [InlineData(1L, 125L, 125L, IntMax, 125L)]
    [InlineData(126L, 125L, 125L, IntMax, 250L)]
    [InlineData(126L, 1000L, 125L, 999L, 0L)]
    [InlineData(126L, 1000L, 125L, 1000L, 1000L)]                  // 1000 = 2^3 * 125, exact upper bound
    [InlineData(IntMax, 1L, IntMax, IntMax, IntMax)]               // single odd candidate at int.MaxValue
    [InlineData(IntMax - 1, 2L, 1L, IntMax, 0L)]                   // 2^31 - 2 = 2 * (2^30 - 1)
    [InlineData((1L << 30) + 1, 1L, 1L, IntMax, 0L)]               // the next power of two is 2^31
    [InlineData((1L << 30) + 1, 1L, 3L, IntMax, 3L << 29)]         // 3 * 2^28 < minimum <= 3 * 2^29
    [InlineData(1L << 30, 1L << 30, 1L, IntMax, 1L << 30)]
    [InlineData((1L << 30) + 1, 1L << 30, IntMax, IntMax, 0L)]     // the only further multiple is 2^31
    public void Hand_checked_cases(long minimum, long step, long maximumOddFactor, long maximum, long expected) =>
        Assert.Equal(expected, Helper.Value(minimum, step, maximumOddFactor, maximum));

    // Every minimum 1..64 against generic steps (2, 3, 5 and 7 factors) and allowances, with upper bounds
    // min - 1 (below the minimum), min, min + step - 1, min + 3 * step and 512.
    // Worst-case iterations: per (minimum, allowance, step) at most 0 + 1 + step + (3 * step + 1) + 512 =
    // 4 * step + 514; summed over the 30 steps (sum 3159) that is 28_056, times 64 minima times 13 allowances
    // gives 23_342_592.
    [Fact]
    public void Small_ranges_match_brute_force_exhaustively()
    {
        long[] steps =
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 15, 16, 20, 24, 25, 32, 40, 48, 50, 64, 80, 100, 125, 128, 200, 250, 375, 500, 1000];
        long[] allowances = [0, 1, 2, 3, 4, 5, 7, 9, 15, 25, 45, 125, IntMax];
        DifferentialRun run = new("Exhaustive small ranges", 24_000_000);

        for (long minimum = 1; minimum <= 64; minimum++)
        {
            foreach (long step in steps)
            {
                foreach (long allowance in allowances)
                {
                    long[] maxima = [minimum - 1, minimum, minimum + step - 1, minimum + 3 * step, 512];
                    foreach (long maximum in maxima)
                        run.CheckWithBoundaryProbes(minimum, step, allowance, maximum, run.Scan(minimum, step, allowance, maximum));
                }
            }
        }

        run.Finish(output);
    }

    // Minima just around powers of two, so the answer often needs a multiplier far above ceil(minimum / step),
    // with maximum = int.MaxValue. Worst-case iterations: one walk is at most max(step, minimum) <= 4097 long,
    // times 16 * 19 * 12 = 3648 cases, giving 14_945_856.
    [Fact]
    public void Minima_near_powers_of_two_match_brute_force_up_to_int_max()
    {
        long[] minima = [255, 257, 511, 513, 719, 720, 721, 767, 769, 1000, 1023, 1025, 2047, 2049, 4095, 4097];
        long[] steps = [1, 2, 4, 8, 16, 32, 64, 128, 256, 5, 10, 20, 40, 80, 125, 250, 400, 1000, 2000];
        long[] allowances = [0, 1, 3, 5, 7, 15, 25, 45, 53, 54, 125, 255];
        DifferentialRun run = new("Minima near powers of two", 15_000_000);

        foreach (long minimum in minima)
        {
            foreach (long step in steps)
            {
                foreach (long allowance in allowances)
                    run.CheckWithBoundaryProbes(minimum, step, allowance, IntMax, run.ScanToIntMax(minimum, step, allowance));
            }
        }

        run.Finish(output);
    }

    // FindOvtTotals call shapes. A row step is lcm(g, need), with g a power of two >= 8 and need a divisor of 1000,
    // which gives g * {1, 5, 25, 125}. Each step is checked with maximum = int.MaxValue and with the bounded
    // maximum = minimum + 2 * step. The test also checks the premise behind the search's early exit: if g alone
    // has no valid HT up to int.MaxValue, no row step has one, and when both have one the g answer is no larger.
    // Worst-case iterations: row walks to int.MaxValue sum(max(step, 4001)) = 142_420 per (minimum, allowance);
    // bounded walks sum(2 * step + 1) = 157_272; g-only walks 6 * 4001 = 24_006. In total
    // (142_420 + 157_272 + 24_006) * 8 * 10 = 25_895_840.
    [Fact]
    public void Ovt_row_steps_match_brute_force_and_respect_the_granularity_only_bound()
    {
        long[] horizontalGranularities = [8, 16, 32, 64, 128, 256];
        long[] needs = [1, 2, 4, 5, 8, 10, 20, 25, 40, 50, 100, 125, 200, 250, 500, 1000];
        long[] minima = [88, 720, 721, 768, 2080, 2144, 3968, 4001];
        long[] allowances = [0, 1, 3, 24, 25, 53, 54, 124, 125, 19_696];
        DifferentialRun run = new("OVT row steps", 26_000_000);

        foreach (long granularity in horizontalGranularities)
        {
            SortedSet<long> steps = new(needs.Select(need => granularity / GreatestCommonDivisor(granularity, need) * need));
            Assert.Equal(new[] { granularity, granularity * 5, granularity * 25, granularity * 125 }, steps.ToArray());

            foreach (long minimum in minima)
            {
                foreach (long allowance in allowances)
                {
                    long granularityOnly = run.ScanToIntMax(minimum, granularity, allowance);
                    run.Check(minimum, granularity, allowance, IntMax, granularityOnly);

                    foreach (long step in steps)
                    {
                        long row = run.ScanToIntMax(minimum, step, allowance);
                        run.CheckWithBoundaryProbes(minimum, step, allowance, IntMax, row);
                        run.Require(
                            row == 0 || (granularityOnly != 0 && granularityOnly <= row),
                            $"granularity-only bound: g {granularity} -> {granularityOnly}, step {step} -> {row} " +
                            $"(minimum {minimum}, allowance {allowance})");

                        long boundedMaximum = minimum + 2 * step;
                        run.CheckWithBoundaryProbes(
                            minimum, step, allowance, boundedMaximum, run.Scan(minimum, step, allowance, boundedMaximum));
                    }
                }
            }
        }

        run.Finish(output);
    }

    // Seeded SplitMix64 samples: steps 2^a * 5^b * {1, 3, 7, 9} up to 8000, minima 1..12000, allowances that
    // are zero, near odd(step), small or large, and three kinds of upper bound: within 6000 of the minimum
    // (70%, including empty ranges), below the minimum (10%), and int.MaxValue (20%).
    // Worst-case iterations: 3000 samples * max(6000, max(8000, 12000)) = 36_000_000.
    [Fact]
    public void Seeded_samples_match_brute_force()
    {
        long[] otherFactors = [1, 3, 7, 9];
        List<long> stepPool = [];
        for (long twos = 1; twos <= 8192; twos *= 2)
        {
            for (long fives = 1; fives <= 125; fives *= 5)
            {
                foreach (long other in otherFactors)
                {
                    long step = twos * fives * other;
                    if (step <= 8000)
                        stepPool.Add(step);
                }
            }
        }

        SplitMix64 random = new(0x0B7_5EED_2026_1109UL);
        DifferentialRun run = new("Seeded samples", 36_000_000);

        for (int sample = 0; sample < 3000; sample++)
        {
            long step = stepPool[(int)random.Below(stepPool.Count)];
            long minimum = 1 + random.Below(12_000);
            long allowance = random.Below(20) switch
            {
                < 3 => 0,
                < 10 => random.Below(4 * OddPart(step) + 1),
                < 15 => random.Below(201),
                _ => random.Below(1_000_001),
            };

            long mode = random.Below(10);
            if (mode < 7)
            {
                long maximum = minimum - 1 + random.Below(6001);
                run.CheckWithBoundaryProbes(minimum, step, allowance, maximum, run.Scan(minimum, step, allowance, maximum));
            }
            else if (mode == 7)
            {
                long maximum = Math.Max(0, minimum - 1 - random.Below(100));
                run.CheckWithBoundaryProbes(minimum, step, allowance, maximum, run.Scan(minimum, step, allowance, maximum));
            }
            else
            {
                run.CheckWithBoundaryProbes(minimum, step, allowance, IntMax, run.ScanToIntMax(minimum, step, allowance));
            }
        }

        run.Finish(output);
    }

    // Narrow windows near int.MaxValue around anchors with few odd factors (o * 2^k in [2^29, 2^31) for small odd o,
    // and 2^31 - 2^k), plus fixed windows ending at int.MaxValue. Each anchor contributes a window around it, the
    // anchor alone, the window above it, and the window below it, which ends exactly one below the anchor.
    // Worst-case iterations: at most 49 anchors * (513 + 1 + 256 + 256) + 1025 for the fixed windows = 51_299
    // per (step, allowance), times 16 * 9 gives 7_387_056.
    [Fact]
    public void Narrow_windows_near_int_max_match_brute_force()
    {
        long[] anchorOddParts = [1, 3, 5, 7, 9, 15, 25, 31, 125, 255, 625, 2047];
        SortedSet<long> anchors = [IntMax];
        foreach (long odd in anchorOddParts)
        {
            for (long value = odd; value <= IntMax; value *= 2)
            {
                if (value >= 1L << 29)
                    anchors.Add(value);
            }
        }

        for (int power = 1; power <= 24; power++)
            anchors.Add((1L << 31) - (1L << power));
        Assert.True(anchors.Count <= 49, $"Work budget premise: {anchors.Count} anchors.");

        List<(long Minimum, long Maximum)> windows =
        [
            (IntMax - 511, IntMax),
            (IntMax, IntMax),
            (IntMax, IntMax - 1),
            (IntMax - 1023, IntMax - 512),
        ];
        foreach (long anchor in anchors)
        {
            windows.Add((anchor - 256, Math.Min(anchor + 256, IntMax)));
            windows.Add((anchor, anchor));
            windows.Add((anchor - 256, anchor - 1));
            if (anchor < IntMax)
                windows.Add((anchor + 1, Math.Min(anchor + 256, IntMax)));
        }

        long[] steps = [1, 2, 3, 8, 16, 64, 1024, 1L << 20, 1L << 30, 5, 25, 125, 40, 1000, 2000, 16_000];
        long[] allowances = [0, 1, 3, 5, 25, 125, 2047, 650_000_000, IntMax];
        DifferentialRun run = new("Narrow windows near int.MaxValue", 7_400_000);

        foreach ((long minimum, long maximum) in windows)
        {
            foreach (long step in steps)
            {
                foreach (long allowance in allowances)
                    run.CheckWithBoundaryProbes(minimum, step, allowance, maximum, run.Scan(minimum, step, allowance, maximum));
            }
        }

        run.Finish(output);
    }

    private static Func<long, long, long, long, long> BindHelper()
    {
        Assembly assembly = typeof(global::BandwidthCalculator.BandwidthCalculator).Assembly;
        Type type = assembly.GetType(TypeName, throwOnError: false)
            ?? throw new InvalidOperationException(
                $"Reflection binding failed: type {TypeName} was not found in {assembly.GetName().Name}. " +
                "Update OvtHorizontalSearchInvariantTests deliberately if the helper moved.");

        MethodInfo[] candidates = type
            .GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => method.Name == MethodName)
            .ToArray();
        string expectedSignature =
            $"static long {MethodName}({string.Join(", ", ExpectedParameterNames.Select(name => "long " + name))})";

        if (candidates.Length != 1)
        {
            throw new InvalidOperationException(
                $"Reflection binding failed: expected exactly one {TypeName}.{expectedSignature}, found " +
                $"{candidates.Length}: [{string.Join("; ", candidates.Select(Describe))}]. " +
                "Update OvtHorizontalSearchInvariantTests deliberately if the helper changed.");
        }

        MethodInfo method = candidates[0];
        ParameterInfo[] parameters = method.GetParameters();
        bool matches =
            method.IsStatic &&
            method.ReturnType == typeof(long) &&
            parameters.Length == ExpectedParameterNames.Length &&
            parameters.All(parameter => parameter.ParameterType == typeof(long)) &&
            parameters.Select(parameter => parameter.Name).SequenceEqual(ExpectedParameterNames);
        if (!matches)
        {
            throw new InvalidOperationException(
                $"Reflection binding failed: expected {TypeName}.{expectedSignature}, found {Describe(method)}. " +
                "Update OvtHorizontalSearchInvariantTests deliberately if the helper's contract changed.");
        }

        return method.CreateDelegate<Func<long, long, long, long, long>>();
    }

    private static string Describe(MethodInfo method) =>
        $"{(method.IsStatic ? "static " : string.Empty)}{method.ReturnType.Name} {method.Name}(" +
        string.Join(", ", method.GetParameters().Select(parameter => $"{parameter.ParameterType.Name} {parameter.Name}")) +
        ")";

    private static long OddPart(long value)
    {
        while (value % 2 == 0)
            value /= 2;
        return value;
    }

    private static long GreatestCommonDivisor(long left, long right)
    {
        while (right != 0)
            (left, right) = (right, left % right);
        return left;
    }

    private sealed class DifferentialRun(string name, long workBudget)
    {
        private const int ReportedFailureLimit = 12;

        private readonly Func<long, long, long, long, long> helper = Helper.Value;
        private readonly List<string> failures = [];
        private int failureCount;
        private long work;
        private int calls;
        private int solutions;
        private int laterMultiples;
        private int noSolutions;

        // Brute force: the least HT in [minimum, maximum] with step | HT and odd(HT) <= allowance, or 0.
        public long Scan(long minimum, long step, long allowance, long maximum)
        {
            for (long candidate = minimum; candidate <= maximum; candidate++)
            {
                work++;
                if (candidate % step == 0 && OddPart(candidate) <= allowance)
                    return candidate;
            }

            return 0;
        }

        // Brute force for maximum = int.MaxValue, walking only as far as the witness step * 2^j >= minimum
        // (see the file header for why that is exhaustive).
        public long ScanToIntMax(long minimum, long step, long allowance)
        {
            long witness = step;
            while (witness < minimum)
                witness *= 2;
            Assert.True(witness <= IntMax, $"Fixture premise: witness {witness} for step {step} exceeds int.MaxValue.");

            long found = Scan(minimum, step, allowance, witness);
            if (OddPart(witness) <= allowance)
            {
                Assert.True(found != 0, $"Oracle premise: witness {witness} is valid, so the walk must find a value.");
                return found;
            }

            Assert.True(found == 0, $"Oracle premise: odd({step}) > {allowance}, yet {found} was accepted.");
            return 0;
        }

        public void Check(long minimum, long step, long allowance, long maximum, long expected)
        {
            calls++;
            if (expected == 0)
            {
                noSolutions++;
            }
            else
            {
                solutions++;
                if (expected != (minimum + step - 1) / step * step)
                    laterMultiples++;
            }

            string call = $"{MethodName}(min {minimum}, step {step}, maxOdd {allowance}, max {maximum})";
            long actual;
            try
            {
                actual = helper(minimum, step, allowance, maximum);
            }
            catch (Exception exception)
            {
                Fail($"{call} threw {exception.GetType().Name}: {exception.Message}; brute force {expected}");
                return;
            }

            if (actual != expected)
                Fail($"{call} = {actual}; brute force {expected}");
        }

        public void CheckWithBoundaryProbes(long minimum, long step, long allowance, long maximum, long expected)
        {
            Check(minimum, step, allowance, maximum, expected);
            if (expected == 0)
                return;

            Check(minimum, step, allowance, expected, expected);
            Check(minimum, step, allowance, expected - 1, 0);
        }

        public void Require(bool condition, string description)
        {
            if (!condition)
                Fail(description);
        }

        public void Finish(ITestOutputHelper output)
        {
            output.WriteLine(
                $"{name}: {calls:N0} helper calls; {solutions:N0} with a solution ({laterMultiples:N0} beyond the first " +
                $"multiple of step at or above the minimum) and {noSolutions:N0} without; {work:N0} brute-force " +
                $"iterations (budget {workBudget:N0}).");

            Assert.True(
                failureCount == 0,
                $"{name}: {failureCount} of {calls} checks failed. First {failures.Count}:{Environment.NewLine}" +
                string.Join(Environment.NewLine, failures));
            Assert.True(work <= workBudget, $"{name}: {work:N0} brute-force iterations exceed the {workBudget:N0} budget.");
            Assert.True(
                solutions > 0 && noSolutions > 0 && laterMultiples > 0,
                $"{name}: degenerate sample set ({solutions} solutions, {noSolutions} without, {laterMultiples} beyond the first multiple).");
        }

        private void Fail(string description)
        {
            failureCount++;
            if (failures.Count < ReportedFailureLimit)
                failures.Add(description);
        }
    }

    // Deterministic SplitMix64, so the samples do not depend on System.Random's seeding implementation.
    private sealed class SplitMix64(ulong seed)
    {
        private ulong state = seed;

        public long Below(long bound)
        {
            unchecked
            {
                ulong z = state += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                return (long)(z % (ulong)bound);
            }
        }
    }
}
