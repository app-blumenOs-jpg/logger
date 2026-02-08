using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using logger.Models;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace logger.Services;

public sealed class VendorThresholdSelectionService
{
    private const int MinorUnitFactor = 100;
    private const int MaxFractionalRowsForEnumeration = 20;

    private readonly NpgsqlDataSource _dataSource;
    private readonly SelectionModelOptions _options;

    public VendorThresholdSelectionService(
        NpgsqlDataSource dataSource,
        IOptions<SelectionModelOptions> options)
    {
        _dataSource = dataSource;
        _options = options.Value;
    }

    public async Task<SelectionResult> SelectAsync(SelectionRequest? request, CancellationToken cancellationToken)
    {
        if (request?.Date is null)
        {
            throw new InvalidDataException("Date is required in the request payload (yyyy-MM-dd).");
        }

        var settings = BuildEffectiveSettings(request);
        ValidateSettings(settings);

        var random = RandomSource.Create(settings.Seed);
        var queryDate = request.Date.Value;
        var sourceLabel = $"database:{queryDate:yyyy-MM-dd}";

        var rows = await LoadRowsForDateAsync(queryDate, settings.SourceQueryTimeout, cancellationToken);
        if (rows.Count == 0)
        {
            throw new InvalidDataException($"No rows matched source query for date {queryDate:yyyy-MM-dd}.");
        }

        var totalAmount = rows.Sum(row => row.Amount);
        if (totalAmount < settings.MinimumTotalAmountToRunEngine)
        {
            return new SelectionResult
            {
                CsvPath = sourceLabel,
                SeedUsed = random.SeedUsed,
                TotalAmount = totalAmount,
                Threshold = 0m,
                SelectedAmount = 0m,
                DeltaFromThreshold = 0m,
                IsExactMatch = false,
                SelectedCount = 0,
                TotalRows = rows.Count,
                SelectedVendorCount = 0,
                TotalVendorCount = rows.Select(row => row.VendorId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                MaxVendorSharePercentInSelection = 0m,
                VendorContributions = [],
                SelectedRows = []
            };
        }

        var threshold = ResolveThreshold(totalAmount, settings.ThresholdBands);
        var targetMinorUnits = ToMinorUnits(threshold);

        var searchResult = FindBestExactCandidate(rows, targetMinorUnits, settings, random);
        if (searchResult.BestCandidate is null)
        {
            if (searchResult.FoundAnyExactCandidate)
            {
                throw new InvalidDataException(
                    "Exact sum exists but no candidate met vendor spread constraints within current solver limits. " +
                    "Relax spread settings or increase MaxSolverAttempts/SearchTimeoutSeconds.");
            }

            throw new InvalidDataException("Could not find an exact sum for the threshold with current rows.");
        }

        var candidate = searchResult.BestCandidate;
        var selectedAmount = candidate.SelectedRows.Sum(row => row.Amount);
        var selectedByVendor = candidate.SelectedRows
            .GroupBy(row => row.VendorId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new VendorContribution(
                group.Key,
                group.Count(),
                group.Sum(row => row.Amount),
                selectedAmount <= 0m ? 0m : Math.Round(group.Sum(row => row.Amount) / selectedAmount * 100m, 4)))
            .OrderByDescending(item => item.Amount)
            .ThenBy(item => item.VendorId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var selectedRows = candidate.SelectedRows
            .Select(row => new SelectedPayment(
                row.PaymentId,
                row.CustomerId,
                row.Amount,
                row.Status,
                row.Channel,
                row.VendorId,
                row.CreatedAt,
                row.Token,
                row.VendorCommissionAmount))
            .ToArray();

        return new SelectionResult
        {
            CsvPath = sourceLabel,
            SeedUsed = random.SeedUsed,
            TotalAmount = totalAmount,
            Threshold = threshold,
            SelectedAmount = selectedAmount,
            DeltaFromThreshold = selectedAmount - threshold,
            IsExactMatch = selectedAmount == threshold,
            SelectedCount = selectedRows.Length,
            TotalRows = rows.Count,
            SelectedVendorCount = selectedByVendor.Length,
            TotalVendorCount = rows.Select(row => row.VendorId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            MaxVendorSharePercentInSelection = selectedByVendor.Length == 0 ? 0m : selectedByVendor.Max(item => item.SharePercent),
            VendorContributions = selectedByVendor,
            SelectedRows = selectedRows
        };
    }

    private async Task<List<PaymentRow>> LoadRowsForDateAsync(
        DateOnly date,
        TimeSpan sourceQueryTimeout,
        CancellationToken cancellationToken)
    {
        var startDate = date.ToDateTime(TimeOnly.MinValue);
        var endDate = startDate.AddDays(1);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              pt."Id"            AS "PaymentId",
              pt."CustomerId",
              pt."Amount",
              pt."Status",
              pt."Channel",
              CASE
                WHEN pt."Channel" = 'Customer' THEN 0
                ELSE COALESCE(pt."VendorId", 0)
              END AS "VendorId",
              pt."VendorCommissionAmount",
              pt."CreatedAt",
              pch."Token"
            FROM "PaymentTransactions" pt
            JOIN "PrepaidCreditHistories" pch
              ON pch."PaymentId" = pt."Id"
            WHERE pt."Status" = 'Confirmed'
              AND pt."IsVending" = true
              AND pch."Token" IS NOT NULL
              AND pch."Token" <> ''
              AND pt."CollectorType" IN ('Vendor', 'Customer')
              AND pt."CreatedAt" >= @startDate
              AND pt."CreatedAt" <  @endDate;
            """;
        command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(sourceQueryTimeout.TotalSeconds));
        command.Parameters.AddWithValue("startDate", NpgsqlDbType.Timestamp, startDate);
        command.Parameters.AddWithValue("endDate", NpgsqlDbType.Timestamp, endDate);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<PaymentRow>();

        var paymentIdOrdinal = reader.GetOrdinal("PaymentId");
        var customerIdOrdinal = reader.GetOrdinal("CustomerId");
        var amountOrdinal = reader.GetOrdinal("Amount");
        var statusOrdinal = reader.GetOrdinal("Status");
        var channelOrdinal = reader.GetOrdinal("Channel");
        var vendorIdOrdinal = reader.GetOrdinal("VendorId");
        var vendorCommissionOrdinal = reader.GetOrdinal("VendorCommissionAmount");
        var createdAtOrdinal = reader.GetOrdinal("CreatedAt");
        var tokenOrdinal = reader.GetOrdinal("Token");

        while (await reader.ReadAsync(cancellationToken))
        {
            var amount = reader.GetFieldValue<decimal>(amountOrdinal);
            if (amount <= 0m)
            {
                continue;
            }

            var createdAtValue = reader.GetValue(createdAtOrdinal);
            var createdAt = createdAtValue switch
            {
                DateTimeOffset dto => dto,
                DateTime dt => dt.Kind == DateTimeKind.Unspecified
                    ? new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))
                    : new DateTimeOffset(dt.ToUniversalTime()),
                _ => DateTimeOffset.MinValue
            };

            decimal? vendorCommissionAmount = null;
            if (!reader.IsDBNull(vendorCommissionOrdinal))
            {
                vendorCommissionAmount = reader.GetFieldValue<decimal>(vendorCommissionOrdinal);
            }

            rows.Add(new PaymentRow(
                PaymentId: ToInvariantString(reader.GetValue(paymentIdOrdinal)),
                CustomerId: ToInvariantString(reader.GetValue(customerIdOrdinal)),
                Amount: amount,
                Status: reader.GetString(statusOrdinal),
                Channel: reader.GetString(channelOrdinal),
                VendorId: ToInvariantString(reader.GetValue(vendorIdOrdinal)),
                CreatedAt: createdAt,
                Token: reader.GetString(tokenOrdinal),
                VendorCommissionAmount: vendorCommissionAmount));
        }

        return rows;
    }

    private static string ToInvariantString(object? value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private static ExactSearchResult FindBestExactCandidate(
        IReadOnlyList<PaymentRow> rows,
        long targetMinorUnits,
        EffectiveSettings settings,
        RandomSource random)
    {
        var rowsByStableOrder = rows
            .Where(row => ToMinorUnits(row.Amount) <= targetMinorUnits)
            .OrderBy(row => row.PaymentId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Token, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (rowsByStableOrder.Length == 0)
        {
            return new ExactSearchResult(null, FoundAnyExactCandidate: false);
        }

        var wholeRows = rowsByStableOrder
            .Where(row => ToMinorUnits(row.Amount) % MinorUnitFactor == 0)
            .ToArray();

        var fractionalPlans = BuildFractionalPlans(rowsByStableOrder, targetMinorUnits);
        var useFractionalDecomposition = fractionalPlans is not null;
        var plans = fractionalPlans ?? [new FractionalPlan([], targetMinorUnits)];

        var shareLimit = settings.MaxVendorSharePercent / 100m;
        SelectionCandidate? best = null;
        var foundAnyExact = false;
        var stopwatch = Stopwatch.StartNew();
        var maxSolverAttempts = Math.Min(settings.Attempts, settings.MaxSolverAttempts);

        for (var attempt = 0; attempt < maxSolverAttempts; attempt++)
        {
            if (stopwatch.Elapsed >= settings.SearchTimeout)
            {
                break;
            }

            var plan = plans[random.NextInt(plans.Count)];
            IReadOnlyList<PaymentRow>? selectedRows;

            if (useFractionalDecomposition)
            {
                selectedRows = TryFindExactSubsetForRows(
                    wholeRows,
                    plan.ResidualTargetMinorUnits,
                    settings,
                    random);

                if (selectedRows is not null && plan.FractionalRows.Length > 0)
                {
                    selectedRows = selectedRows
                        .Concat(plan.FractionalRows)
                        .ToArray();
                }
            }
            else
            {
                selectedRows = TryFindExactSubsetForRows(
                    rowsByStableOrder,
                    targetMinorUnits,
                    settings,
                    random);
            }

            if (selectedRows is null)
            {
                continue;
            }

            foundAnyExact = true;
            var candidate = BuildCandidate(selectedRows);
            var isBalanced = candidate.SelectedVendorCount >= settings.MinVendorCount &&
                             candidate.MaxVendorShareFraction <= shareLimit;
            if (isBalanced)
            {
                return new ExactSearchResult(candidate, FoundAnyExactCandidate: true);
            }

            if (best is null || IsBetterBalancedCandidate(candidate, best, random))
            {
                best = candidate;
            }
        }

        return new ExactSearchResult(best, foundAnyExact);
    }

    private static IReadOnlyList<PaymentRow>? TryFindExactSubsetForRows(
        IReadOnlyList<PaymentRow> rows,
        long targetMinorUnits,
        EffectiveSettings settings,
        RandomSource random)
    {
        if (targetMinorUnits < 0)
        {
            return null;
        }

        if (targetMinorUnits == 0)
        {
            return [];
        }

        var usableRows = rows
            .Where(row => ToMinorUnits(row.Amount) > 0 && ToMinorUnits(row.Amount) <= targetMinorUnits)
            .ToArray();
        if (usableRows.Length == 0)
        {
            return null;
        }

        var divisor = targetMinorUnits;
        foreach (var row in usableRows)
        {
            divisor = Gcd(divisor, ToMinorUnits(row.Amount));
        }

        if (divisor <= 0 || targetMinorUnits % divisor != 0)
        {
            return null;
        }

        var scaledTarget = checked((int)(targetMinorUnits / divisor));
        var canUseDense = scaledTarget <= settings.MaxScaledTarget;
        if (canUseDense)
        {
            var normalizedRows = usableRows
                .Select(row => new NormalizedRow(row, checked((int)(ToMinorUnits(row.Amount) / divisor))))
                .Where(row => row.ScaledAmount > 0 && row.ScaledAmount <= scaledTarget)
                .ToArray();
            random.Shuffle(normalizedRows);
            return TryFindExactSubsetDense(normalizedRows, scaledTarget);
        }

        var sparseRows = usableRows.ToArray();
        random.Shuffle(sparseRows);
        return TryFindExactSubsetSparse(sparseRows, targetMinorUnits, settings.MaxSparseStates);
    }

    private static SelectionCandidate BuildCandidate(IReadOnlyList<PaymentRow> selectedRows)
    {
        var total = selectedRows.Sum(row => row.Amount);
        var grouped = selectedRows
            .GroupBy(row => row.VendorId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Sum(row => row.Amount))
            .ToArray();

        var maxShare = total <= 0m || grouped.Length == 0
            ? 0m
            : grouped.Max() / total;

        var vendorCount = selectedRows
            .Select(row => row.VendorId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        return new SelectionCandidate(selectedRows, vendorCount, maxShare);
    }

    private static bool IsBetterBalancedCandidate(
        SelectionCandidate candidate,
        SelectionCandidate best,
        RandomSource random)
    {
        if (candidate.SelectedVendorCount != best.SelectedVendorCount)
        {
            return candidate.SelectedVendorCount > best.SelectedVendorCount;
        }

        if (candidate.MaxVendorShareFraction != best.MaxVendorShareFraction)
        {
            return candidate.MaxVendorShareFraction < best.MaxVendorShareFraction;
        }

        if (candidate.SelectedRows.Count != best.SelectedRows.Count)
        {
            return candidate.SelectedRows.Count > best.SelectedRows.Count;
        }

        return random.Chance(0.5);
    }

    private static IReadOnlyList<PaymentRow>? TryFindExactSubsetDense(
        IReadOnlyList<NormalizedRow> rows,
        int scaledTarget)
    {
        var previousSum = new int[scaledTarget + 1];
        var previousIndex = new int[scaledTarget + 1];
        Array.Fill(previousSum, -1);
        Array.Fill(previousIndex, -1);
        previousSum[0] = -2;

        for (var i = 0; i < rows.Count; i++)
        {
            var amount = rows[i].ScaledAmount;
            for (var sum = scaledTarget - amount; sum >= 0; sum--)
            {
                if (previousSum[sum] == -1 || previousSum[sum + amount] != -1)
                {
                    continue;
                }

                previousSum[sum + amount] = sum;
                previousIndex[sum + amount] = i;
            }
        }

        if (previousSum[scaledTarget] == -1)
        {
            return null;
        }

        var selected = new List<PaymentRow>();
        var cursor = scaledTarget;
        while (cursor > 0)
        {
            var rowIndex = previousIndex[cursor];
            if (rowIndex < 0)
            {
                return null;
            }

            selected.Add(rows[rowIndex].Row);
            cursor = previousSum[cursor];
        }

        selected.Reverse();
        return selected;
    }

    private static IReadOnlyList<PaymentRow>? TryFindExactSubsetSparse(
        IReadOnlyList<PaymentRow> rows,
        long targetMinorUnits,
        int maxSparseStates)
    {
        var reachable = new HashSet<long> { 0 };
        var previous = new Dictionary<long, (long Prev, int RowIndex)>();

        for (var i = 0; i < rows.Count; i++)
        {
            var amount = ToMinorUnits(rows[i].Amount);
            if (amount <= 0 || amount > targetMinorUnits)
            {
                continue;
            }

            var snapshot = reachable.ToArray();
            var newSums = new List<long>(snapshot.Length / 8 + 1);
            for (var s = 0; s < snapshot.Length; s++)
            {
                var next = snapshot[s] + amount;
                if (next > targetMinorUnits || reachable.Contains(next))
                {
                    continue;
                }

                previous[next] = (snapshot[s], i);
                newSums.Add(next);
            }

            foreach (var value in newSums)
            {
                reachable.Add(value);
            }

            if (reachable.Count > maxSparseStates)
            {
                return null;
            }

            if (reachable.Contains(targetMinorUnits))
            {
                break;
            }
        }

        if (!reachable.Contains(targetMinorUnits))
        {
            return null;
        }

        var selected = new List<PaymentRow>();
        var cursor = targetMinorUnits;
        while (cursor > 0)
        {
            if (!previous.TryGetValue(cursor, out var link))
            {
                return null;
            }

            selected.Add(rows[link.RowIndex]);
            cursor = link.Prev;
        }

        selected.Reverse();
        return selected;
    }

    private static List<FractionalPlan>? BuildFractionalPlans(
        IReadOnlyList<PaymentRow> rows,
        long targetMinorUnits)
    {
        var fractionalRows = rows
            .Where(row => ToMinorUnits(row.Amount) % MinorUnitFactor != 0)
            .ToArray();

        if (fractionalRows.Length == 0)
        {
            return [new FractionalPlan([], targetMinorUnits)];
        }

        if (fractionalRows.Length > MaxFractionalRowsForEnumeration)
        {
            return null;
        }

        var fractionalMinorUnits = fractionalRows
            .Select(row => ToMinorUnits(row.Amount))
            .ToArray();

        var plans = new List<FractionalPlan>();
        var maskCount = 1 << fractionalRows.Length;
        for (var mask = 0; mask < maskCount; mask++)
        {
            var sum = 0L;
            var selected = new List<PaymentRow>();

            for (var bit = 0; bit < fractionalRows.Length; bit++)
            {
                if ((mask & (1 << bit)) == 0)
                {
                    continue;
                }

                sum += fractionalMinorUnits[bit];
                if (sum > targetMinorUnits)
                {
                    break;
                }

                selected.Add(fractionalRows[bit]);
            }

            var residualTarget = targetMinorUnits - sum;
            if (residualTarget < 0 || residualTarget % MinorUnitFactor != 0)
            {
                continue;
            }

            plans.Add(new FractionalPlan(selected.ToArray(), residualTarget));
        }

        return plans.Count == 0 ? [new FractionalPlan([], targetMinorUnits)] : plans;
    }

    private EffectiveSettings BuildEffectiveSettings(SelectionRequest request)
    {
        var thresholdBands = (_options.ThresholdBands ?? [])
            .OrderBy(item => item.MinTotalAmount)
            .ToArray();

        return new EffectiveSettings(
            MaxVendorSharePercent: request.MaxVendorSharePercent ?? _options.MaxVendorSharePercent,
            MinimumTotalAmountToRunEngine: _options.MinimumTotalAmountToRunEngine,
            MinVendorCount: request.MinVendorCount ?? _options.MinVendorCount,
            Attempts: request.Attempts ?? _options.Attempts,
            MaxSolverAttempts: _options.MaxSolverAttempts,
            SearchTimeout: TimeSpan.FromSeconds(_options.SearchTimeoutSeconds),
            SourceQueryTimeout: TimeSpan.FromSeconds(_options.SourceQueryTimeoutSeconds),
            Seed: request.Seed ?? _options.Seed,
            MaxScaledTarget: _options.MaxScaledTarget,
            MaxSparseStates: _options.MaxSparseStates,
            ThresholdBands: thresholdBands);
    }

    private static void ValidateSettings(EffectiveSettings settings)
    {
        if (settings.Attempts < 1 || settings.Attempts > 20_000)
        {
            throw new InvalidDataException("Attempts must be between 1 and 20000.");
        }

        if (settings.MaxSolverAttempts < 1 || settings.MaxSolverAttempts > 2_000)
        {
            throw new InvalidDataException("MaxSolverAttempts must be between 1 and 2000.");
        }

        if (settings.SearchTimeout <= TimeSpan.Zero || settings.SearchTimeout > TimeSpan.FromMinutes(10))
        {
            throw new InvalidDataException("SearchTimeoutSeconds must be in range 1 to 600.");
        }

        if (settings.SourceQueryTimeout <= TimeSpan.Zero || settings.SourceQueryTimeout > TimeSpan.FromMinutes(10))
        {
            throw new InvalidDataException("SourceQueryTimeoutSeconds must be in range 1 to 600.");
        }

        if (settings.MinVendorCount < 1)
        {
            throw new InvalidDataException("MinVendorCount must be at least 1.");
        }

        if (settings.MaxVendorSharePercent <= 0m || settings.MaxVendorSharePercent > 100m)
        {
            throw new InvalidDataException("MaxVendorSharePercent must be within (0, 100].");
        }

        if (settings.MinimumTotalAmountToRunEngine < 0m)
        {
            throw new InvalidDataException("MinimumTotalAmountToRunEngine cannot be negative.");
        }

        if (settings.MaxScaledTarget < 1)
        {
            throw new InvalidDataException("MaxScaledTarget must be at least 1.");
        }

        if (settings.MaxSparseStates < 10_000)
        {
            throw new InvalidDataException("MaxSparseStates must be at least 10000.");
        }

        if (settings.ThresholdBands.Length == 0)
        {
            throw new InvalidDataException("At least one threshold band is required.");
        }

        foreach (var band in settings.ThresholdBands)
        {
            if (band.MinTotalAmount < 0m || band.Threshold <= 0m)
            {
                throw new InvalidDataException("Threshold bands must have non-negative MinTotalAmount and positive Threshold.");
            }
        }
    }

    private static decimal ResolveThreshold(decimal totalAmount, IReadOnlyList<ThresholdBandOptions> bands)
    {
        var matchingBand = bands
            .Where(band => totalAmount >= band.MinTotalAmount)
            .OrderBy(band => band.MinTotalAmount)
            .LastOrDefault();

        if (matchingBand is null)
        {
            throw new InvalidDataException("No threshold band matches the current total amount.");
        }

        return matchingBand.Threshold;
    }

    private static long ToMinorUnits(decimal amount) =>
        checked((long)decimal.Round(amount * MinorUnitFactor, 0, MidpointRounding.AwayFromZero));

    private static long Gcd(long left, long right)
    {
        left = Math.Abs(left);
        right = Math.Abs(right);
        while (right != 0)
        {
            var swap = left % right;
            left = right;
            right = swap;
        }

        return left;
    }

    private sealed class RandomSource
    {
        private readonly Random? _deterministicRandom;

        private RandomSource(int? seed)
        {
            SeedUsed = seed;
            _deterministicRandom = seed is null ? null : new Random(seed.Value);
        }

        public int? SeedUsed { get; }

        public static RandomSource Create(int? seed) => new(seed);

        public void Shuffle<T>(IList<T> values)
        {
            for (var i = values.Count - 1; i > 0; i--)
            {
                var j = NextInt(i + 1);
                (values[i], values[j]) = (values[j], values[i]);
            }
        }

        public bool Chance(double probability)
        {
            var value = NextInt(10_000) / 10_000d;
            return value < probability;
        }

        public int NextInt(int upperExclusive)
        {
            if (_deterministicRandom is not null)
            {
                return _deterministicRandom.Next(upperExclusive);
            }

            return RandomNumberGenerator.GetInt32(upperExclusive);
        }
    }

    private sealed record EffectiveSettings(
        decimal MaxVendorSharePercent,
        decimal MinimumTotalAmountToRunEngine,
        int MinVendorCount,
        int Attempts,
        int MaxSolverAttempts,
        TimeSpan SearchTimeout,
        TimeSpan SourceQueryTimeout,
        int? Seed,
        int MaxScaledTarget,
        int MaxSparseStates,
        ThresholdBandOptions[] ThresholdBands);

    private sealed record NormalizedRow(PaymentRow Row, int ScaledAmount);

    private sealed record FractionalPlan(PaymentRow[] FractionalRows, long ResidualTargetMinorUnits);

    private sealed record ExactSearchResult(SelectionCandidate? BestCandidate, bool FoundAnyExactCandidate);

    private sealed record SelectionCandidate(
        IReadOnlyList<PaymentRow> SelectedRows,
        int SelectedVendorCount,
        decimal MaxVendorShareFraction);

    private sealed record PaymentRow(
        string PaymentId,
        string CustomerId,
        decimal Amount,
        string Status,
        string Channel,
        string VendorId,
        DateTimeOffset CreatedAt,
        string Token,
        decimal? VendorCommissionAmount);
}
