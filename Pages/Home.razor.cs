using System.Globalization;
using ApexCharts;
using MyPrivateWatchlist.Components;
using MyPrivateWatchlist.Models;

namespace MyPrivateWatchlist.Pages;

// Charts (ApexCharts) and the data behind the expanded "See more" panels.
public partial class Home
{
    private static readonly string[] Palette =
        { "#6366f1", "#10b981", "#f59e0b", "#0ea5e9", "#ec4899", "#8b5cf6", "#14b8a6", "#f97316", "#84cc16", "#64748b" };

    private const string PercentFormatter = "function(v){ return v == null ? '—' : Math.round(v) + '%'; }";
    private const string RatingFormatter = "function(v){ return v == null ? '—' : Number(v).toFixed(1); }";
    private const string IntFormatter = "function(v){ return v == null ? '—' : Math.round(v); }";
    private const string HideZeroFormatter = "function(v){ return v > 0 ? v : ''; }";

    private sealed record ChartPoint(string Label, decimal Value, string? Color = null, int Lower = 0, int Upper = 0, string? Note = null);
    private sealed record ComboPoint(string Label, decimal Count, decimal? Average);
    private sealed record SeriesPoint(string Series, string Label, decimal Value);
    private sealed record Disagreement(WatchlistItem Item, int Mine, double Tmdb, double Diff);
    private sealed record YearDetail(int Year, int Count, double Hours, double? AverageRating, int ReactionCount, double LikePercent, string BusiestMonth, int ActiveMonths);

    // Bumped whenever the library data behind the charts changes, so keyed charts rebuild only then.
    private int _statsVersion;
    private string _statsSignature = "";

    // Main page charts
    private List<ChartPoint> MonthPoints = new();
    private List<ChartPoint> RatingBucketPoints = new();
    private List<ChartPoint> ReactionPoints = new();
    private List<ChartPoint> ProfilePoints = new();

    // Activity details
    private List<ChartPoint> PrevYearMonthPoints = new();
    private List<ChartPoint> YearTotalPoints = new();
    private List<(int Year, List<ChartPoint> Months)> HeatmapRows = new();
    private List<ChartPoint> WeekdayPoints = new();
    private List<YearDetail> YearDetails = new();
    private double SelectedYearHours;
    private double? SelectedYearAvgRating;
    private int? PreviousYearSamePeriod;

    // Rating details
    private List<ChartPoint> FineRatingPoints = new();
    private List<ComboPoint> RatingByWatchYear = new();
    private List<ComboPoint> RatingByDecade = new();
    private List<WatchlistItem> RatingVsTmdbItems = new();
    private List<WatchlistItem> TopRatedItems = new();
    private List<Disagreement> Disagreements = new();
    private double RatingStdDev;
    private double? TmdbDelta;
    private double ExcellentPercent;

    // Reaction details
    private List<ChartPoint> LikeRateByRating = new();
    private List<ChartPoint> LikeRateByGenre = new();
    private double? AvgRatingLiked;
    private double? AvgRatingDisliked;

    // Genre details
    private List<ChartPoint> GenreTreemapPoints = new();
    private List<SeriesPoint> GenreTrend = new();
    private List<string> GenreTrendNames = new();
    private List<ChartPoint> GenreRatingPoints = new();

    // Director details
    private List<ChartPoint> DirectorTopPoints = new();
    private List<ChartPoint> DirectorBestPoints = new();
    private int RepeatDirectorCount;

    // Profile details
    private List<ComboPoint> DecadeCombo = new();
    private List<ComboPoint> RuntimeCombo = new();
    private List<ChartPoint> TypePoints = new();
    private List<TasteInsight> DecadeInsights = new();
    private double TotalHours;
    private double AverageRuntime;
    private int? MedianReleaseYear;
    private WatchlistItem? OldestTitle;

    private List<StatColumn<YearDetail>> YearColumns = new();
    private List<StatColumn<TasteInsight>> GenreColumns = new();
    private List<StatColumn<TasteInsight>> DirectorColumns = new();
    private List<StatColumn<TasteInsight>> DecadeColumns = new();

    // ---------- Chart options ----------

    private ApexChartOptions<ChartPoint> MonthOptions = null!;
    private ApexChartOptions<ChartPoint> MonthCompareOptions = null!;
    private ApexChartOptions<ChartPoint> RatingBucketOptions = null!;
    private ApexChartOptions<ChartPoint> DonutOptions = null!;
    private ApexChartOptions<ChartPoint> ProfileOptions = null!;
    private ApexChartOptions<ChartPoint> ColumnOptions = null!;
    private ApexChartOptions<ChartPoint> PercentColumnOptions = null!;
    private ApexChartOptions<ChartPoint> HorizontalOptions = null!;
    private ApexChartOptions<ChartPoint> HorizontalPercentOptions = null!;
    private ApexChartOptions<ChartPoint> HorizontalRatingOptions = null!;
    private ApexChartOptions<ChartPoint> HeatmapOptions = null!;
    private ApexChartOptions<ChartPoint> TreemapOptions = null!;
    private ApexChartOptions<ChartPoint> TypeDonutOptions = null!;
    private ApexChartOptions<ComboPoint> ComboOptions = null!;
    private ApexChartOptions<SeriesPoint> StackedOptions = null!;
    private ApexChartOptions<WatchlistItem> ScatterOptions = null!;

    private void InitCharts()
    {
        MonthOptions = BarOptions<ChartPoint>(dataLabels: true);
        MonthOptions.Yaxis = new List<YAxis> { new() { Show = false, Min = 0 } };

        MonthCompareOptions = BarOptions<ChartPoint>(legend: true);
        MonthCompareOptions.Stroke = new Stroke { Width = new List<double> { 0, 3 }, Curve = Curve.Smooth };
        MonthCompareOptions.Markers = new Markers { Size = 4 };
        MonthCompareOptions.Yaxis = new List<YAxis> { new() { Min = 0, DecimalsInFloat = 0 } };

        RatingBucketOptions = BarOptions<ChartPoint>(dataLabels: true);
        RatingBucketOptions.Yaxis = new List<YAxis> { new() { Show = false, Min = 0 } };
        RatingBucketOptions.Tooltip = new Tooltip { Y = new TooltipY { Formatter = "function(v){ return v + ' titles'; }" } };

        DonutOptions = DonutBase(new List<string> { "#22c55e", "#ef4444", "#cbd5e1" }, "Titles");
        TypeDonutOptions = DonutBase(Palette.ToList(), "Watched");

        ProfileOptions = BarOptions<ChartPoint>(dataLabels: true);
        ProfileOptions.Yaxis = new List<YAxis> { new() { Show = false, Min = 0 } };

        ColumnOptions = BarOptions<ChartPoint>();
        ColumnOptions.Yaxis = new List<YAxis> { new() { Min = 0, DecimalsInFloat = 0 } };

        PercentColumnOptions = BarOptions<ChartPoint>();
        PercentColumnOptions.Yaxis = new List<YAxis> { new() { Min = 0, Max = 100, TickAmount = 4, Labels = new YAxisLabels { Formatter = PercentFormatter } } };
        PercentColumnOptions.Tooltip = new Tooltip { Y = new TooltipY { Formatter = PercentFormatter } };

        HorizontalOptions = BarOptions<ChartPoint>(horizontal: true, dataLabels: true);
        HorizontalOptions.Tooltip = new Tooltip { Y = new TooltipY { Formatter = IntFormatter } };

        HorizontalPercentOptions = BarOptions<ChartPoint>(horizontal: true, dataLabels: true, labelFormatter: PercentFormatter);
        HorizontalPercentOptions.Xaxis = new XAxis { Min = 0, Max = 100, Labels = new XAxisLabels { Formatter = PercentFormatter } };
        HorizontalPercentOptions.Tooltip = new Tooltip { Y = new TooltipY { Formatter = PercentFormatter } };

        HorizontalRatingOptions = BarOptions<ChartPoint>(horizontal: true, dataLabels: true, labelFormatter: RatingFormatter);
        HorizontalRatingOptions.Xaxis = new XAxis { Min = 0, Max = 100 };
        HorizontalRatingOptions.Tooltip = new Tooltip { Y = new TooltipY { Formatter = RatingFormatter } };

        HeatmapOptions = BaseOptions<ChartPoint>();
        HeatmapOptions.Colors = new List<string> { "#10b981" };
        HeatmapOptions.DataLabels = new DataLabels { Enabled = true, Formatter = HideZeroFormatter, Style = new DataLabelsStyle { Colors = new List<string> { "#0f172a" }, FontSize = "11px" } };
        HeatmapOptions.Stroke = new Stroke { Width = 2, Colors = new List<string> { "#fff" } };
        HeatmapOptions.PlotOptions = new PlotOptions
        {
            Heatmap = new PlotOptionsHeatmap
            {
                Radius = 4,
                ShadeIntensity = 0.65,
                ColorScale = new PlotOptionsHeatmapColorScale
                {
                    Ranges = new List<PlotOptionsHeatmapColorScaleRange> { new() { From = 0, To = 0, Color = "#f1f5f9", Name = "None" } }
                }
            }
        };

        TreemapOptions = BaseOptions<ChartPoint>();
        TreemapOptions.Colors = Palette.ToList();
        TreemapOptions.DataLabels = new DataLabels { Enabled = true, Style = new DataLabelsStyle { FontSize = "13px" } };
        TreemapOptions.PlotOptions = new PlotOptions { Treemap = new PlotOptionsTreemap { Distributed = true, EnableShades = false } };

        ComboOptions = BarOptions<ComboPoint>(legend: true);
        ComboOptions.Colors = new List<string> { "#c7d2fe", "#f59e0b" };
        ComboOptions.Stroke = new Stroke { Width = new List<double> { 0, 3 }, Curve = Curve.Smooth };
        ComboOptions.Markers = new Markers { Size = 4 };
        ComboOptions.Yaxis = new List<YAxis>
        {
            new() { Min = 0, DecimalsInFloat = 0, Title = new AxisTitle { Text = "Titles" } },
            new() { Opposite = true, Min = 0, Max = 100, TickAmount = 5, Title = new AxisTitle { Text = "Avg rating" }, Labels = new YAxisLabels { Formatter = IntFormatter } }
        };
        ComboOptions.Tooltip = new Tooltip { Shared = true, Intersect = false };

        StackedOptions = BarOptions<SeriesPoint>(legend: true);
        StackedOptions.Chart.Stacked = true;
        StackedOptions.Colors = Palette.ToList();
        StackedOptions.Yaxis = new List<YAxis> { new() { Min = 0, DecimalsInFloat = 0 } };

        ScatterOptions = BaseOptions<WatchlistItem>();
        ScatterOptions.Colors = new List<string> { "#6366f1" };
        ScatterOptions.Markers = new Markers { Size = 5, FillOpacity = 0.55, StrokeWidth = 0 };
        ScatterOptions.Xaxis = new XAxis { Min = 0, Max = 100, TickAmount = 10, Title = new AxisTitle { Text = "TMDB score (×10)" } };
        ScatterOptions.Yaxis = new List<YAxis> { new() { Min = 0, Max = 100, TickAmount = 5, Title = new AxisTitle { Text = "Your rating" } } };

        YearColumns = new()
        {
            new() { Label = "Year", Numeric = false, Text = r => r.Year.ToString(), SortKey = r => r.Year },
            new() { Label = "Watched", Text = r => r.Count.ToString(), SortKey = r => r.Count, HeatValue = r => r.Count },
            new() { Label = "Hours", Title = "Sum of runtimes", Text = r => r.Hours.ToString("0"), SortKey = r => r.Hours, HeatValue = r => r.Hours },
            new() { Label = "Active months", Text = r => r.ActiveMonths.ToString(), SortKey = r => r.ActiveMonths },
            new() { Label = "Busiest", Text = r => r.BusiestMonth },
            new() { Label = "Avg rating", Template = r => RatingCell(r.AverageRating), SortKey = r => r.AverageRating },
            new() { Label = "Liked", Title = "Share of reacted titles that were liked", Text = r => r.ReactionCount > 0 ? $"{r.LikePercent:0}%" : "—", SortKey = r => r.ReactionCount > 0 ? r.LikePercent : null }
        };

        GenreColumns = TasteColumns("Genre", r => builder =>
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "class", "home-table-link");
            builder.AddAttribute(2, "title", $"Open {r.Name} in Watched");
            builder.AddAttribute(3, "onclick", Microsoft.AspNetCore.Components.EventCallback.Factory.Create(this, () => OpenGenre(r.Name)));
            builder.AddContent(4, r.Name);
            builder.CloseElement();
        });

        DirectorColumns = TasteColumns("Director", r => builder =>
        {
            builder.OpenElement(0, "a");
            builder.AddAttribute(1, "class", "home-table-link");
            builder.AddAttribute(2, "href", GetPersonNameUrl(r.Name));
            builder.AddContent(3, r.Name);
            builder.CloseElement();
        });

        DecadeColumns = TasteColumns("Decade", r => builder => builder.AddContent(0, r.Name), includeShare: true);
        DecadeColumns[0] = new() { Label = "Decade", Numeric = false, Text = r => r.Name, SortKey = r => r.Name };
    }

    private List<StatColumn<TasteInsight>> TasteColumns(string label, Microsoft.AspNetCore.Components.RenderFragment<TasteInsight> name, bool includeShare = true)
    {
        var columns = new List<StatColumn<TasteInsight>>
        {
            new() { Label = label, Numeric = false, Template = name, SortKey = r => r.Name },
            new() { Label = "Watched", Text = r => r.Count.ToString(), SortKey = r => r.Count, HeatValue = r => r.Count },
        };
        if (includeShare)
            columns.Add(new() { Label = "Share", Title = "Share of watched titles", Text = r => FormatPercent(Percentage(r.Count, WatchedCount)), SortKey = r => r.Count });
        columns.AddRange(new StatColumn<TasteInsight>[]
        {
            new() { Label = "Avg rating", Title = "Your average rating (rated titles in brackets)", Template = r => RatingCell(r.AverageRating, r.RatedCount), SortKey = r => r.AverageRating },
            new() { Label = "vs TMDB", Title = "Your average rating minus TMDB's (×10) on the same titles", Template = r => DeltaCell(r.TmdbDelta), SortKey = r => r.TmdbDelta },
            new() { Label = "Liked", Title = "Share of reacted titles that were liked", Text = r => r.ReactionCount > 0 ? $"{r.LikePercent:0}%" : "—", SortKey = r => r.ReactionCount > 0 ? r.LikePercent : null, HeatValue = r => r.ReactionCount > 0 ? r.LikePercent : null },
            new() { Label = "Hours", Title = "Sum of runtimes", Text = r => r.Hours.ToString("0"), SortKey = r => r.Hours },
            new() { Label = "Best", Numeric = false, Title = "Your highest-rated title", Text = r => r.BestTitle ?? "—", SortKey = r => r.BestTitle }
        });
        return columns;
    }

    private static Microsoft.AspNetCore.Components.RenderFragment RatingCell(double? rating, int? sample = null) => builder =>
    {
        if (!rating.HasValue)
        {
            builder.AddContent(0, "—");
            return;
        }
        builder.OpenElement(1, "strong");
        builder.AddAttribute(2, "style", $"color:{Visuals.GetRatingColor(rating.Value)}");
        builder.AddContent(3, rating.Value.ToString("0.0"));
        builder.CloseElement();
        if (sample.HasValue)
        {
            builder.OpenElement(4, "small");
            builder.AddAttribute(5, "class", "text-muted ms-1");
            builder.AddContent(6, $"({sample})");
            builder.CloseElement();
        }
    };

    private static Microsoft.AspNetCore.Components.RenderFragment DeltaCell(double? delta) => builder =>
    {
        if (!delta.HasValue)
        {
            builder.AddContent(0, "—");
            return;
        }
        builder.OpenElement(1, "span");
        builder.AddAttribute(2, "style", $"color:{(delta >= 0 ? "#059669" : "#dc2626")}");
        builder.AddContent(3, FormatDelta(delta.Value));
        builder.CloseElement();
    };

    private static string FormatDelta(double delta) => (delta >= 0 ? "+" : "−") + Math.Abs(delta).ToString("0.0");

    private static ApexChartOptions<T> BaseOptions<T>(bool legend = false) where T : class => new()
    {
        Chart = new Chart
        {
            Toolbar = new Toolbar { Show = false },
            Zoom = new Zoom { Enabled = false },
            FontFamily = "inherit",
            ForeColor = "#64748b",
            ParentHeightOffset = 0
        },
        Grid = new Grid { BorderColor = "#eef2f7", Padding = new Padding { Left = 6, Right = 6 } },
        DataLabels = new DataLabels { Enabled = false },
        Legend = new Legend { Show = legend, Position = LegendPosition.Top, HorizontalAlign = Align.Right, FontWeight = 650 },
    };

    private static ApexChartOptions<T> BarOptions<T>(bool horizontal = false, bool dataLabels = false, bool legend = false, string? labelFormatter = null) where T : class
    {
        var options = BaseOptions<T>(legend);
        options.PlotOptions = new PlotOptions
        {
            Bar = new PlotOptionsBar
            {
                Horizontal = horizontal,
                BorderRadius = 5,
                BorderRadiusApplication = BorderRadiusApplication.End,
                ColumnWidth = "58%",
                BarHeight = "64%",
                DataLabels = new PlotOptionsBarDataLabels { Position = horizontal ? BarDataLabelPosition.Bottom : BarDataLabelPosition.Top }
            }
        };
        if (dataLabels)
        {
            options.DataLabels = new DataLabels
            {
                Enabled = true,
                Formatter = labelFormatter ?? HideZeroFormatter,
                OffsetY = horizontal ? 0 : -20,
                OffsetX = horizontal ? 4 : 0,
                TextAnchor = horizontal ? TextAnchor.Start : TextAnchor.Middle,
                Style = new DataLabelsStyle { FontSize = "11px", FontWeight = 800, Colors = new List<string> { horizontal ? "#fff" : "#475569" } }
            };
        }
        if (horizontal) options.Grid.Xaxis = new GridXAxis { Lines = new Lines { Show = true } };
        return options;
    }

    private static ApexChartOptions<ChartPoint> DonutBase(List<string> colors, string totalLabel)
    {
        var options = BaseOptions<ChartPoint>(legend: true);
        options.Colors = colors;
        options.Legend!.Position = LegendPosition.Bottom;
        options.Legend.HorizontalAlign = Align.Center;
        options.Stroke = new Stroke { Width = 2, Colors = new List<string> { "#fff" } };
        options.DataLabels = new DataLabels { Enabled = true, Formatter = "function(v){ return Math.round(v) + '%'; }" };
        options.PlotOptions = new PlotOptions
        {
            Pie = new PlotOptionsPie
            {
                ExpandOnClick = false,
                Donut = new PlotOptionsDonut
                {
                    Size = "64%",
                    Labels = new DonutLabels { Show = true, Total = new DonutLabelTotal { Show = true, ShowAlways = true, Label = totalLabel } }
                }
            }
        };
        return options;
    }

    // ---------- Data ----------

    /// <summary>Main page chart data. Cheap; runs on every library change.</summary>
    private void CalculateChartData(List<WatchlistItem> watched)
    {
        var signature = string.Join('|', TotalCount, WatchedCount, RatedCount, LikedCount, DislikedCount, SelectedYear,
            watched.Sum(i => (long)(i.Rating20 ?? 0)), watched.Sum(i => i.DateAdded.Ticks % 1_000_000_007));
        if (signature != _statsSignature)
        {
            _statsSignature = signature;
            _statsVersion++;
        }

        MonthPoints = MoviesPerMonth.Select(m => new ChartPoint(m.Key, m.Value)).ToList();
        RatingBucketPoints = RatingDistribution
            .Select(b => new ChartPoint(b.ShortLabel == "10" ? "91–100" : b.Label, b.Count, Visuals.GetRatingHex(b.Upper - 5), b.Lower, b.Upper))
            .ToList();
        ReactionPoints = new List<ChartPoint>
        {
            new("Liked", LikedCount),
            new("Disliked", DislikedCount),
            new("No reaction", UnmarkedCount)
        };
        CalculateProfilePoints();
    }

    private void CalculateProfilePoints()
    {
        var color = _profileView switch { "runtime" => "#0ea5e9", "types" => "#8b5cf6", _ => "#6366f1" };
        ProfilePoints = CurrentProfileDistribution.Select(e => new ChartPoint(e.Key, e.Value, color)).ToList();
    }

    private void SetProfileView(string view)
    {
        _profileView = view;
        CalculateProfilePoints();
    }

    /// <summary>Everything the expanded panels show. Only computed while a panel is open.</summary>
    private void CalculateDetails()
    {
        var watched = Watchlist.Items.Where(i => i.Status == WatchlistStatus.Watched).ToList();
        var rated = watched.Where(i => i.Rating20.HasValue).ToList();

        // ----- Activity -----
        var previousYear = SelectedYear - 1;
        PrevYearMonthPoints = Enumerable.Range(1, 12)
            .Select(m => new ChartPoint(new DateTime(SelectedYear, m, 1).ToString("MMM"),
                watched.Count(i => i.DateAdded.Year == previousYear && i.DateAdded.Month == m)))
            .ToList();

        var selectedYearItems = watched.Where(i => i.DateAdded.Year == SelectedYear).ToList();
        SelectedYearHours = selectedYearItems.Sum(i => i.Runtime ?? 0) / 60d;
        var selectedRated = selectedYearItems.Where(i => i.Rating20.HasValue).ToList();
        SelectedYearAvgRating = selectedRated.Count > 0 ? selectedRated.Average(i => i.Rating20!.Value) : null;

        // Compare against the same stretch of last year (Jan 1 → today's date) for the current year.
        var now = DateTime.Now;
        if (watched.Any(i => i.DateAdded.Year == previousYear))
        {
            var cutoff = SelectedYear == now.Year ? now.DayOfYear : 366;
            PreviousYearSamePeriod = watched.Count(i => i.DateAdded.Year == previousYear && i.DateAdded.DayOfYear <= cutoff);
        }
        else PreviousYearSamePeriod = null;

        var years = AvailableYears.OrderBy(y => y).ToList();
        YearTotalPoints = years.Select(y => new ChartPoint(y.ToString(), watched.Count(i => i.DateAdded.Year == y),
            y == SelectedYear ? "#10b981" : "#a7f3d0")).ToList();

        HeatmapRows = years.Select(y => (y, Enumerable.Range(1, 12)
                .Select(m => new ChartPoint(new DateTime(y, m, 1).ToString("MMM"), watched.Count(i => i.DateAdded.Year == y && i.DateAdded.Month == m)))
                .ToList()))
            .ToList();

        var weekdayOrder = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        WeekdayPoints = weekdayOrder
            .Select(d => new ChartPoint(CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(d), watched.Count(i => i.DateAdded != default && i.DateAdded.DayOfWeek == d),
                d is DayOfWeek.Saturday or DayOfWeek.Sunday ? "#f59e0b" : "#6366f1"))
            .ToList();

        YearDetails = ActivityByYear.Select(y =>
        {
            var items = watched.Where(i => i.DateAdded.Year == y.Year).ToList();
            var r = items.Where(i => i.Rating20.HasValue).ToList();
            var reacted = items.Where(i => i.IsLiked.HasValue).ToList();
            return new YearDetail(y.Year, y.Count, items.Sum(i => i.Runtime ?? 0) / 60d,
                r.Count > 0 ? r.Average(i => i.Rating20!.Value) : null,
                reacted.Count, reacted.Count > 0 ? reacted.Count(i => i.IsLiked == true) * 100d / reacted.Count : 0,
                y.BusiestMonth, y.ActiveMonths);
        }).ToList();

        // ----- Ratings -----
        FineRatingPoints = Enumerable.Range(0, 20)
            .Select(i =>
            {
                var lower = i * 5 + 1;
                var upper = (i + 1) * 5;
                return new ChartPoint($"{lower}–{upper}", rated.Count(m => m.Rating20 >= lower && m.Rating20 <= upper), Visuals.GetRatingHex(upper - 2), lower, upper);
            })
            .ToList();

        if (rated.Count > 1)
        {
            var mean = rated.Average(i => i.Rating20!.Value);
            RatingStdDev = Math.Sqrt(rated.Sum(i => Math.Pow(i.Rating20!.Value - mean, 2)) / (rated.Count - 1));
        }
        else RatingStdDev = 0;
        ExcellentPercent = Percentage(rated.Count(i => i.Rating20 >= 80), rated.Count);

        RatingByWatchYear = years
            .Select(y => rated.Where(i => i.DateAdded.Year == y).ToList())
            .Zip(years, (items, y) => new ComboPoint(y.ToString(), items.Count, items.Count > 0 ? (decimal)Math.Round(items.Average(i => i.Rating20!.Value), 1) : null))
            .ToList();

        RatingByDecade = rated
            .Where(i => i.ParsedYear > 0)
            .GroupBy(i => i.ParsedYear / 10 * 10)
            .OrderBy(g => g.Key)
            .Select(g => new ComboPoint($"{g.Key}s", g.Count(), (decimal)Math.Round(g.Average(i => i.Rating20!.Value), 1)))
            .ToList();

        RatingVsTmdbItems = rated.Where(i => i.VoteAverage is > 0).ToList();
        TmdbDelta = RatingVsTmdbItems.Count > 0 ? RatingVsTmdbItems.Average(i => i.Rating20!.Value - i.VoteAverage!.Value * 10) : null;

        TopRatedItems = rated
            .OrderByDescending(i => i.Rating20)
            .ThenByDescending(i => i.IsLiked == true)
            .ThenByDescending(i => i.DateAdded)
            .Take(10)
            .ToList();

        Disagreements = RatingVsTmdbItems
            .Select(i => new Disagreement(i, i.Rating20!.Value, i.VoteAverage!.Value * 10, i.Rating20!.Value - i.VoteAverage!.Value * 10))
            .OrderByDescending(d => Math.Abs(d.Diff))
            .Take(10)
            .ToList();

        // ----- Reactions -----
        var reactedAll = Watchlist.Items.Where(i => i.IsLiked.HasValue).ToList();
        LikeRateByRating = Enumerable.Range(1, 10)
            .Select(index =>
            {
                var lower = (index - 1) * 10 + 1;
                var upper = index * 10;
                var bucket = reactedAll.Where(i => i.Rating20 >= lower && i.Rating20 <= upper).ToList();
                return new ChartPoint($"{lower}–{upper}", bucket.Count > 0 ? (decimal)Math.Round(bucket.Count(i => i.IsLiked == true) * 100d / bucket.Count) : 0,
                    Visuals.GetRatingHex(upper - 5), lower, upper, $"{bucket.Count} reacted");
            })
            .ToList();

        LikeRateByGenre = AllGenreInsights
            .Where(g => g.ReactionCount >= 3)
            .OrderByDescending(g => g.LikePercent)
            .ThenByDescending(g => g.ReactionCount)
            .Take(12)
            .Select(g => new ChartPoint(g.Name, (decimal)Math.Round(g.LikePercent), g.LikePercent >= 50 ? "#22c55e" : "#ef4444"))
            .ToList();

        var likedRated = rated.Where(i => i.IsLiked == true).ToList();
        var dislikedRated = rated.Where(i => i.IsLiked == false).ToList();
        AvgRatingLiked = likedRated.Count > 0 ? likedRated.Average(i => i.Rating20!.Value) : null;
        AvgRatingDisliked = dislikedRated.Count > 0 ? dislikedRated.Average(i => i.Rating20!.Value) : null;

        // ----- Genres -----
        GenreTreemapPoints = AllGenreInsights.Take(24).Select(g => new ChartPoint(g.Name, g.Count)).ToList();

        GenreTrendNames = AllGenreInsights.Take(6).Select(g => g.Name).ToList();
        GenreTrend = GenreTrendNames
            .SelectMany(name => years.Select(y => new SeriesPoint(name, y.ToString(),
                watched.Count(i => i.DateAdded.Year == y && i.GenresList.Contains(name, StringComparer.OrdinalIgnoreCase)))))
            .ToList();

        GenreRatingPoints = AllGenreInsights
            .Where(g => g.RatedCount >= 3 && g.AverageRating.HasValue)
            .OrderByDescending(g => g.AverageRating)
            .Take(15)
            .Select(g => new ChartPoint(g.Name, (decimal)Math.Round(g.AverageRating!.Value, 1), Visuals.GetRatingHex(g.AverageRating.Value), Note: $"{g.RatedCount} rated"))
            .ToList();

        // ----- Directors -----
        RepeatDirectorCount = AllDirectorInsights.Count(d => d.Count >= 2);
        DirectorTopPoints = AllDirectorInsights
            .Take(15)
            .Select(d => new ChartPoint(d.Name, d.Count, d.AverageRating.HasValue ? Visuals.GetRatingHex(d.AverageRating.Value) : "#94a3b8"))
            .ToList();
        DirectorBestPoints = AllDirectorInsights
            .Where(d => d.RatedCount >= 2 && d.AverageRating.HasValue)
            .OrderByDescending(d => d.AverageRating)
            .ThenByDescending(d => d.RatedCount)
            .Take(15)
            .Select(d => new ChartPoint(d.Name, (decimal)Math.Round(d.AverageRating!.Value, 1), Visuals.GetRatingHex(d.AverageRating.Value), Note: $"{d.RatedCount} rated"))
            .ToList();

        // ----- Profile -----
        var withRuntime = watched.Where(i => i.Runtime > 0).ToList();
        TotalHours = withRuntime.Sum(i => i.Runtime!.Value) / 60d;
        AverageRuntime = withRuntime.Count > 0 ? withRuntime.Average(i => i.Runtime!.Value) : 0;
        var releaseYears = watched.Where(i => i.ParsedYear > 0).Select(i => i.ParsedYear).OrderBy(y => y).ToList();
        MedianReleaseYear = releaseYears.Count > 0 ? releaseYears[releaseYears.Count / 2] : null;
        OldestTitle = watched.Where(i => i.ParsedYear > 0).OrderBy(i => i.ParsedYear).FirstOrDefault();

        DecadeInsights = watched
            .Where(i => i.ParsedYear > 0)
            .GroupBy(i => i.ParsedYear / 10 * 10)
            .OrderBy(g => g.Key)
            .Select(g => CreateTasteInsight($"{g.Key}s", g))
            .ToList();
        DecadeCombo = DecadeInsights
            .Select(d => new ComboPoint(d.Name, d.Count, d.AverageRating.HasValue ? (decimal)Math.Round(d.AverageRating.Value, 1) : null))
            .ToList();

        var runtimeBands = new (string Label, int Min, int Max)[]
        {
            ("<80", 1, 79), ("80–89", 80, 89), ("90–99", 90, 99), ("100–109", 100, 109), ("110–119", 110, 119),
            ("120–134", 120, 134), ("135–149", 135, 149), ("150–179", 150, 179), ("180+", 180, int.MaxValue)
        };
        RuntimeCombo = runtimeBands
            .Select(b =>
            {
                var items = withRuntime.Where(i => i.Runtime >= b.Min && i.Runtime <= b.Max).ToList();
                var r = items.Where(i => i.Rating20.HasValue).ToList();
                return new ComboPoint(b.Label, items.Count, r.Count > 0 ? (decimal)Math.Round(r.Average(i => i.Rating20!.Value), 1) : null);
            })
            .ToList();

        TypePoints = TitleTypeDistribution.Select(t => new ChartPoint(t.Key, t.Value)).ToList();
    }

    private void OnRatingBucketSelected(SelectedData<ChartPoint> data)
    {
        var point = data.DataPoint?.Items?.FirstOrDefault();
        if (point is { Value: > 0 }) OpenRatingRange(point.Lower, point.Upper);
    }

    private void OnGenreSelected(SelectedData<ChartPoint> data)
    {
        var point = data.DataPoint?.Items?.FirstOrDefault();
        if (point != null) OpenGenre(point.Label);
    }

    private void OnYearSelected(SelectedData<ChartPoint> data)
    {
        var point = data.DataPoint?.Items?.FirstOrDefault();
        if (point != null && int.TryParse(point.Label, out var year)) OpenYear(year);
    }

    private void OpenYear(int year)
    {
        SelectedYear = year;
        var watched = Watchlist.Items.Where(i => i.Status == WatchlistStatus.Watched).ToList();
        CalculateActivity(watched);
        CalculateChartData(watched);
        CalculateDetails();
    }
}
