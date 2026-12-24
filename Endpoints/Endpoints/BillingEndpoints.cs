using System.Text.Json;

namespace CsharpBlazorBoilerplate.Endpoints;

// --- Модели данных ---
public class Meter
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Unit { get; set; } = "кВт·ч";
    public List<TariffTier> Tiers { get; set; } = new();
    public List<MeterReading> Readings { get; set; } = new();
}

public class TariffTier
{
    public int Order { get; set; }
    public decimal? MaxVolume { get; set; } // null = безлимит
    public decimal PricePerUnit { get; set; }
}

public class MeterReading
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Date { get; set; }
    public decimal Value { get; set; }
}

public class Receipt
{
    public Guid ReadingId { get; set; }
    public DateTime PeriodEnd { get; set; }
    public int MonthsCovered { get; set; }
    public decimal TotalVolume { get; set; }
    public decimal TotalCost { get; set; }
    public List<TierBreakdown> Breakdown { get; set; } = new();
}

public class TierBreakdown
{
    public int TierOrder { get; set; }
    public decimal Volume { get; set; }
    public decimal PricePerUnit { get; set; }
    public decimal Cost { get; set; }
}

// --- Сервис расчётов и хранения ---
public class BillingService
{
    // Используем системную временную папку, куда есть права на запись в Docker/Linux
    private readonly string _filePath = Path.Combine(Path.GetTempPath(), "salomatin_storage.json");
    public List<Meter> Meters { get; private set; } = new();

    public BillingService()
    {
        LoadData();
    }

    public Receipt CalculateReceipt(MeterReading prev, MeterReading current, List<TariffTier> tiers)
    {
        decimal totalVolume = current.Value - prev.Value;
        if (totalVolume < 0)
            throw new InvalidOperationException("Текущее показание не может быть меньше предыдущего.");

        int months = ((current.Date.Year - prev.Date.Year) * 12) + current.Date.Month - prev.Date.Month;
        if (months <= 0) months = 1;

        decimal monthlyVolume = totalVolume / months;
        decimal remainingMonthlyVolume = monthlyVolume;
        decimal prevTierLimit = 0m;

        var breakdown = new List<TierBreakdown>();
        decimal rawTotalCost = 0m;

        foreach (var tier in tiers.OrderBy(t => t.Order))
        {
            if (remainingMonthlyVolume <= 0) break;

            decimal tierCapacity = tier.MaxVolume.HasValue
                ? tier.MaxVolume.Value - prevTierLimit
                : decimal.MaxValue;

            decimal allocatedMonthly = Math.Min(remainingMonthlyVolume, tierCapacity);
            decimal allocatedTotal = allocatedMonthly * months;
            decimal tierCost = allocatedTotal * tier.PricePerUnit;

            breakdown.Add(new TierBreakdown
            {
                TierOrder = tier.Order,
                Volume = Math.Round(allocatedTotal, 3),
                PricePerUnit = tier.PricePerUnit,
                Cost = Math.Round(tierCost, 2, MidpointRounding.ToEven)
            });

            rawTotalCost += tierCost;
            remainingMonthlyVolume -= allocatedMonthly;
            if (tier.MaxVolume.HasValue) prevTierLimit = tier.MaxVolume.Value;
        }

        return new Receipt
        {
            ReadingId = current.Id,
            PeriodEnd = current.Date,
            MonthsCovered = months,
            TotalVolume = totalVolume,
            TotalCost = Math.Round(rawTotalCost, 2, MidpointRounding.ToEven),
            Breakdown = breakdown
        };
    }

    public List<Receipt> GetAllReceipts(Meter meter)
    {
        var sorted = meter.Readings.OrderBy(r => r.Date).ToList();
        var receipts = new List<Receipt>();

        for (int i = 1; i < sorted.Count; i++)
        {
            receipts.Add(CalculateReceipt(sorted[i - 1], sorted[i], meter.Tiers));
        }

        return receipts;
    }

    public void AddReading(Guid meterId, DateTime date, decimal value)
    {
        var meter = Meters.First(m => m.Id == meterId);
        var sorted = meter.Readings.OrderBy(r => r.Date).ToList();

        if (sorted.Any(r => r.Date.Date == date.Date))
            throw new ArgumentException("Показание на эту дату уже существует.");

        var prev = sorted.LastOrDefault(r => r.Date < date);
        var next = sorted.FirstOrDefault(r => r.Date > date);

        if (prev != null && value < prev.Value)
            throw new ArgumentException($"Значение ({value}) меньше предыдущего ({prev.Value} от {prev.Date:d}).");

        if (next != null && value > next.Value)
            throw new ArgumentException($"Значение ({value}) больше следующего ({next.Value} от {next.Date:d}).");

        meter.Readings.Add(new MeterReading { Date = date, Value = value });
        SaveData();
    }

    public void UpdateReading(Guid meterId, Guid readingId, decimal newValue)
    {
        var meter = Meters.First(m => m.Id == meterId);
        var sorted = meter.Readings.OrderBy(r => r.Date).ToList();
        int idx = sorted.FindIndex(r => r.Id == readingId);

        if (idx == -1) return;

        if (idx > 0 && newValue < sorted[idx - 1].Value)
            throw new ArgumentException($"Новое значение меньше предыдущего ({sorted[idx - 1].Value}).");

        if (idx < sorted.Count - 1 && newValue > sorted[idx + 1].Value)
            throw new ArgumentException($"Новое значение больше следующего ({sorted[idx + 1].Value}).");

        sorted[idx].Value = newValue;
        SaveData();
    }

    public (decimal AvgMonthlyVolume, decimal ForecastCost) GetForecast(Meter meter)
    {
        var receipts = GetAllReceipts(meter);
        if (!receipts.Any()) return (0m, 0m);

        decimal totalVol = receipts.Sum(r => r.TotalVolume);
        int totalMonths = receipts.Sum(r => r.MonthsCovered);
        decimal avgVol = Math.Round(totalVol / totalMonths, 2);

        var dummyPrev = new MeterReading { Date = DateTime.Today.AddMonths(-1), Value = 0 };
        var dummyCurr = new MeterReading { Date = DateTime.Today, Value = avgVol };
        var forecastReceipt = CalculateReceipt(dummyPrev, dummyCurr, meter.Tiers);

        return (avgVol, forecastReceipt.TotalCost);
    }

    public void ResetDemoData()
    {
        Meters = new List<Meter>
        {
            new Meter
            {
                Name = "Электроэнергия (Ступенчатый тариф)",
                Unit = "кВт·ч",
                Tiers = new List<TariffTier>
                {
                    new() { Order = 1, MaxVolume = 150m, PricePerUnit = 4.50m },
                    new() { Order = 2, MaxVolume = 300m, PricePerUnit = 6.20m },
                    new() { Order = 3, MaxVolume = null, PricePerUnit = 8.90m }
                },
                Readings = new List<MeterReading>
                {
                    new() { Date = new DateTime(2026, 1, 25), Value = 1000m },
                    new() { Date = new DateTime(2026, 2, 25), Value = 1140m },
                    new() { Date = new DateTime(2026, 4, 25), Value = 1460m }
                }
            }
        };
        SaveData();
    }

    public void SaveData()
    {
        var json = JsonSerializer.Serialize(Meters, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_filePath, json);
    }

    private void LoadData()
    {
        if (File.Exists(_filePath))
        {
            var json = File.ReadAllText(_filePath);
            Meters = JsonSerializer.Deserialize<List<Meter>>(json) ?? new();
        }
        else
        {
            ResetDemoData();
        }
    }
}

// --- API Эндпоинты ---
public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/meters", (BillingService billing) => Results.Ok(billing.Meters));
        app.MapGet("/api/test", () => Results.Ok(BillingSelfTests.RunAll()));
    }
}

// --- C# Модульные самотесты ---
public static class BillingSelfTests
{
    public static List<string> RunAll()
    {
        var results = new List<string>();
        var service = new BillingService();
        var tiers = new List<TariffTier>
        {
            new() { Order = 1, MaxVolume = 100m, PricePerUnit = 5.00m },
            new() { Order = 2, MaxVolume = 200m, PricePerUnit = 7.00m },
            new() { Order = 3, MaxVolume = null, PricePerUnit = 10.00m }
        };

        var r0 = service.CalculateReceipt(
            new MeterReading { Date = new DateTime(2026, 1, 1), Value = 100m },
            new MeterReading { Date = new DateTime(2026, 2, 1), Value = 100m },
            tiers);
        AssertEqual(0m, r0.TotalCost, "Тест 1 (Нулевой расход)", results);

        var r100 = service.CalculateReceipt(
            new MeterReading { Date = new DateTime(2026, 1, 1), Value = 0m },
            new MeterReading { Date = new DateTime(2026, 2, 1), Value = 100m },
            tiers);
        AssertEqual(500.00m, r100.TotalCost, "Тест 2 (Граница 100)", results);

        var r100_01 = service.CalculateReceipt(
            new MeterReading { Date = new DateTime(2026, 1, 1), Value = 0m },
            new MeterReading { Date = new DateTime(2026, 2, 1), Value = 100.01m },
            tiers);
        AssertEqual(500.07m, r100_01.TotalCost, "Тест 3 (+0.01 сверх лимита)", results);

        var rSkip = service.CalculateReceipt(
            new MeterReading { Date = new DateTime(2026, 1, 1), Value = 1000m },
            new MeterReading { Date = new DateTime(2026, 3, 1), Value = 1200m },
            tiers);
        AssertEqual(1000.00m, rSkip.TotalCost, "Тест 4 (Пропущенный месяц)", results);

        return results;
    }

    private static void AssertEqual(decimal expected, decimal actual, string testName, List<string> results)
    {
        if (expected == actual)
            results.Add($"[OK] {testName}: ожидалось {expected}, получено {actual}");
        else
            results.Add($"[FAIL] {testName}: ожидалось {expected}, получено {actual}");
    }
}
