using MyPrivateWatchlist.Models;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;
using Microsoft.Extensions.Logging;

namespace MyPrivateWatchlist.Services;

public class WatchlistService
{
    private readonly HttpClient _http;
    private readonly LocalStorageService _storage;
    private readonly IConfiguration _config;
    private readonly IJSRuntime _js;
    private readonly Microsoft.AspNetCore.Components.NavigationManager _nav;
    private readonly ILogger<WatchlistService> _logger;
    private readonly Dictionary<string, TmdbMovie> _movieCache = new();
    private readonly Dictionary<string, TmdbMovie> _movieDetailsByIdCache = new();
    private readonly Dictionary<string, List<string>> _backdropPathsCache = new();
    private readonly Dictionary<int, TmdbCollection> _collectionCache = new();
    private readonly Dictionary<int, TmdbPerson> _personCache = new();
    private readonly Dictionary<int, TmdbPersonCombinedCredits> _personCreditsCache = new();
    private Dictionary<string, WatchlistItemDetails> _detailsStore = new();
    private Dictionary<int, string> _genreMap = new();
    private CancellationTokenSource? _saveDebounceCts;
    private CancellationTokenSource? _searchDebounceCts;
    private readonly TimeSpan _searchDebounceDelay = TimeSpan.FromMilliseconds(220);
    private Task? _initializeTask;
    private bool _genreMapLoadStarted;
    public bool IsInitializing { get; private set; } = true;
    public string? ToastMessage { get; private set; }

    public async Task ShowToastAsync(string message, int durationMs = 3000)
    {
        ToastMessage = message;
        NotifyStateChanged();
        await Task.Delay(durationMs);
        if (ToastMessage == message)
        {
            ToastMessage = null;
            NotifyStateChanged();
        }
    }

    public List<WatchlistItem> Items { get; set; } = new();
    public List<CustomCollection> Collections { get; set; } = new();

    
    private List<WatchlistItem> _watchingCached = new();
    private List<WatchlistItem> _watchedCached = new();
    private List<WatchlistItem> _filteredCached = new();
    private List<WatchlistItem> _filteredWatchedCached = new();
    
    // Global Modal State
    public WatchlistItem? SelectedItem { get; private set; }
    public TmdbMovie? SelectedMovie { get; private set; }
    public bool IsModalOpen { get; private set; }
    public bool IsLoadingDetails { get; private set; }
    
    // Franchise Page State
    public TmdbCollection? SelectedCollection { get; private set; }
    public bool IsFranchisePageOpen { get; private set; }

    // Person Profile State
    public TmdbPerson? SelectedPerson { get; private set; }
    public TmdbPersonCombinedCredits? SelectedPersonCredits { get; private set; }
    public bool IsPersonProfileOpen { get; private set; }
    public bool IsLoadingPerson { get; private set; }

    // Side Panel State
    public bool IsSidePanelOpen { get; private set; }
    public bool UseSidePanel { get; set; } = true; // Toggle for side panel vs modal on desktop

    // Cached mobile state to avoid JS interop delay on first click
    private bool? _lastIsMobile = null;
    private bool _showDetailsInProgress = false;

    /// <summary>Seed the cached isMobile value from the layout on first render.</summary>
    public void PrimeIsMobileCache(bool isMobile) => _lastIsMobile ??= isMobile;

    public class TabFilterState
    {
        public string SearchQuery { get; set; } = "";
        public string SelectedType { get; set; } = "All";
        public string SelectedGenre { get; set; } = "All";
        public string StartYear { get; set; } = "";
        public string EndYear { get; set; } = "";
        public int FilterMinRating20 { get; set; } = 0;
        public int FilterMaxRating20 { get; set; } = 100;
        public double FilterMinVote { get; set; } = 0;
        public double FilterMaxVote { get; set; } = 10;
        public AdvancedFilterState AdvancedFilter { get; set; } = new() { IsActive = true };
        public string SortColumn { get; set; } = "DateAdded";
        public bool SortDescending { get; set; } = true;
        public int RandomSeed { get; set; } = 0;
    }

    private Dictionary<string, TabFilterState> _tabFilters = new()
    {
        { "watchlist", new TabFilterState() },
        { "watched", new TabFilterState() },
        { "watching", new TabFilterState() },
        { "collections", new TabFilterState() }
    };

    private string _activeTab = "watchlist";
    public string ActiveTab 
    { 
        get => _activeTab; 
        set 
        { 
            if (_activeTab != value)
            {
                _activeTab = value;
                NotifyStateChanged();
            }
        } 
    }
    public TabFilterState CurrentFilters => _tabFilters.TryGetValue(ActiveTab.ToLower(), out var f) ? f : _tabFilters["watchlist"];

    private static readonly Dictionary<string, ulong> _genreBitMap = new(StringComparer.OrdinalIgnoreCase);
    private static ulong EnsureGenreBit(string genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return 0;
        if (_genreBitMap.TryGetValue(genre, out var bit)) return bit;
        if (_genreBitMap.Count >= 64) return 0; // ulong supports 64 distinct genres
        var newBit = 1UL << _genreBitMap.Count;
        _genreBitMap[genre] = newBit;
        return newBit;
    }

    private static ulong GetMaskForGenres(IEnumerable<string> genres)
    {
        ulong mask = 0;
        foreach (var g in genres) mask |= EnsureGenreBit(g);
        return mask;
    }

    // Basic property redirects for compatibility with existing components
    public string SelectedType { get => CurrentFilters.SelectedType; set { CurrentFilters.SelectedType = value; NotifyStateChanged(); } }
    public string SelectedGenre { get => CurrentFilters.SelectedGenre; set { CurrentFilters.SelectedGenre = value; NotifyStateChanged(); } }
    public string StartYear { get => CurrentFilters.StartYear; set { CurrentFilters.StartYear = value; NotifyStateChanged(); } }
    public string EndYear { get => CurrentFilters.EndYear; set { CurrentFilters.EndYear = value; NotifyStateChanged(); } }
    public string SearchQuery { get => CurrentFilters.SearchQuery; set { CurrentFilters.SearchQuery = value; DebounceSearchRefresh(); } }
    public string SortColumn { get => CurrentFilters.SortColumn; set { CurrentFilters.SortColumn = value; NotifyStateChanged(); } }
    public bool SortDescending { get => CurrentFilters.SortDescending; set { CurrentFilters.SortDescending = value; NotifyStateChanged(); } }

    public int FilterMinRating20 { get => CurrentFilters.FilterMinRating20; set { CurrentFilters.FilterMinRating20 = value; NotifyStateChanged(); } }
    public int FilterMaxRating20 { get => CurrentFilters.FilterMaxRating20; set { CurrentFilters.FilterMaxRating20 = value; NotifyStateChanged(); } }
    public double FilterMinVote { get => CurrentFilters.FilterMinVote; set { CurrentFilters.FilterMinVote = value; NotifyStateChanged(); } }
    public double FilterMaxVote { get => CurrentFilters.FilterMaxVote; set { CurrentFilters.FilterMaxVote = value; NotifyStateChanged(); } }
    public AdvancedFilterState AdvancedFilter { get => CurrentFilters.AdvancedFilter; set { CurrentFilters.AdvancedFilter = value; NotifyStateChanged(); } }

    // Legacy redirects for separate sort properties
    public string WatchedSortColumn { get => _tabFilters["watched"].SortColumn; set { _tabFilters["watched"].SortColumn = value; NotifyStateChanged(); } }
    public bool WatchedSortDescending { get => _tabFilters["watched"].SortDescending; set { _tabFilters["watched"].SortDescending = value; NotifyStateChanged(); } }
    public string WatchingSortColumn { get => _tabFilters["watching"].SortColumn; set { _tabFilters["watching"].SortColumn = value; NotifyStateChanged(); } }
    public bool WatchingSortDescending { get => _tabFilters["watching"].SortDescending; set { _tabFilters["watching"].SortDescending = value; NotifyStateChanged(); } }


    private RatingSystem _ratingSystem = RatingSystem.HundredPoint;
    public RatingSystem RatingSystem 
    { 
        get => _ratingSystem; 
        set { _ratingSystem = value; _ = _storage.SaveAsync("rating_system", value); NotifyStateChanged(); } 
    }

    private bool _enableSearchHistory = false;
    public bool EnableSearchHistory 
    { 
        get => _enableSearchHistory; 
        set { _enableSearchHistory = value; _ = _storage.SaveAsync("enable_search_history", value); if(!value) ClearSearchHistory(); NotifyStateChanged(); } 
    }

    private string _tmdbApiKey = "";
    public string TmdbApiKey
    {
        get => _tmdbApiKey;
        set { _tmdbApiKey = value; _ = _storage.SaveAsync("tmdb_apikey", value); NotifyStateChanged(); }
    }

    public List<string> SearchHistory { get; set; } = new();

    public void AddToSearchHistory(string query)
    {
        if (!EnableSearchHistory || string.IsNullOrWhiteSpace(query)) return;
        
        query = query.Trim();
        SearchHistory.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        SearchHistory.Insert(0, query);
        
        if (SearchHistory.Count > 10)
            SearchHistory = SearchHistory.Take(10).ToList();
            
        _ = _storage.SaveAsync("search_history", SearchHistory);
    }

    public void RemoveFromSearchHistory(string query)
    {
        SearchHistory.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        _ = _storage.SaveAsync("search_history", SearchHistory);
        NotifyStateChanged();
    }

    public void ClearSearchHistory()
    {
        SearchHistory.Clear();
        _ = _storage.SaveAsync("search_history", SearchHistory);
    }

    public event Action? OnStateChanged;
    /// <summary>Raised after library data (items/collections) is written to storage; UI-only changes don't raise it.</summary>
    public event Action? OnLibraryPersisted;
    public void NotifyStateChanged(bool fullRefresh = false) 
    {
        if (fullRefresh) 
        {
            foreach (var item in Items) 
            {
                if (item.GenreMask == 0) item.GenreMask = GetMaskForGenres(item.GenresList);
            }
            RefreshCalculatedLists(true);
        }
        else
        {
            var f = CurrentFilters;
            if (f.AdvancedFilter.IsActive)
            {
                f.AdvancedFilter.IncludedGenresMask = GetMaskForGenres(f.AdvancedFilter.IncludedGenres);
                f.AdvancedFilter.ExcludedGenresMask = GetMaskForGenres(f.AdvancedFilter.ExcludedGenres);
            }

            if (ActiveTab == "watchlist") _watchlistDirty = true;
            else if (ActiveTab == "watched") _watchedDirty = true;
            else if (ActiveTab == "watching") _watchingDirty = true;
            RefreshCalculatedLists();
        }
        OnStateChanged?.Invoke();
    }
    
    private void RefreshWatchingCache()
    {
        _watchingCached = Items.Where(i => i.Status == WatchlistStatus.Watching).ToList();
    }

    private bool _watchlistDirty = true;
    private bool _watchedDirty = true;
    private bool _watchingDirty = true;

    private void RefreshCalculatedLists(bool forceAll = false)
    {
        if (forceAll) { _watchlistDirty = _watchedDirty = _watchingDirty = true; }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var wl = _tabFilters["watchlist"];
        var wd = _tabFilters["watched"];
        var wg = _tabFilters["watching"];

        if (_watchingDirty)
        {
            var watching = Items.Where(i => i.Status == WatchlistStatus.Watching && PassesFilters(i, wg)).ToList();
            _watchingCached = (wg.SortColumn switch
            {
                "Year" => wg.SortDescending ? watching.OrderByDescending(m => m.ParsedYear) : watching.OrderBy(m => m.ParsedYear),
                "Type" => wg.SortDescending ? watching.OrderByDescending(m => m.TitleType) : watching.OrderBy(m => m.TitleType),
                "DateAdded" => wg.SortDescending ? watching.OrderByDescending(m => m.DateAdded) : watching.OrderBy(m => m.DateAdded),
                _ => wg.SortDescending ? watching.OrderByDescending(m => m.Title) : watching.OrderBy(m => m.Title)
            }).ToList();
            _watchingDirty = false;
            _logger.LogDebug("[Perf] Refresh: Watching ({Count} items, {ElapsedMs}ms)", watching.Count, sw.ElapsedMilliseconds);
            sw.Restart();
        }

        if (_watchlistDirty)
        {
            var pendingFiltered = Items.Where(i => i.Status == WatchlistStatus.Pending && PassesFilters(i, wl)).ToList();
            if (wl.SortColumn == "Random")
            {
                var rng = new Random(wl.RandomSeed == 0 ? 1 : wl.RandomSeed);
                _filteredCached = pendingFiltered.OrderBy(_ => rng.Next()).ToList();
            }
            else
            {
                _filteredCached = (wl.SortColumn switch
                {
                    "Year" => wl.SortDescending ? pendingFiltered.OrderByDescending(m => m.ParsedYear) : pendingFiltered.OrderBy(m => m.ParsedYear),
                    "Type" => wl.SortDescending ? pendingFiltered.OrderByDescending(m => m.TitleType) : pendingFiltered.OrderBy(m => m.TitleType),
                    "DateAdded" => wl.SortDescending ? pendingFiltered.OrderByDescending(m => m.DateAdded) : pendingFiltered.OrderBy(m => m.DateAdded),
                    _ => wl.SortDescending ? pendingFiltered.OrderByDescending(m => m.Title) : pendingFiltered.OrderBy(m => m.Title)
                }).ToList();
            }
            _watchlistDirty = false;
            _logger.LogDebug("[Perf] Refresh: Watchlist ({Count} items, {ElapsedMs}ms)", pendingFiltered.Count, sw.ElapsedMilliseconds);
            sw.Restart();
        }

        if (_watchedDirty)
        {
            var watchedFiltered = Items.Where(i => i.Status == WatchlistStatus.Watched && PassesFilters(i, wd)).ToList();
            if (wd.SortColumn == "Random")
            {
                var rng = new Random(wd.RandomSeed == 0 ? 1 : wd.RandomSeed);
                _filteredWatchedCached = watchedFiltered.OrderBy(_ => rng.Next()).ToList();
            }
            else
            {
                _filteredWatchedCached = (wd.SortColumn switch
                {
                    "Rating" => wd.SortDescending ? watchedFiltered.OrderByDescending(m => m.Rating20 ?? 0) : watchedFiltered.OrderBy(m => m.Rating20 ?? 0),
                    "Year" => wd.SortDescending ? watchedFiltered.OrderByDescending(m => m.ParsedYear) : watchedFiltered.OrderBy(m => m.ParsedYear),
                    "Type" => wd.SortDescending ? watchedFiltered.OrderByDescending(m => m.TitleType) : watchedFiltered.OrderBy(m => m.TitleType),
                    "DateAdded" => wd.SortDescending ? watchedFiltered.OrderByDescending(m => m.DateAdded) : watchedFiltered.OrderBy(m => m.DateAdded),
                    _ => wd.SortDescending ? watchedFiltered.OrderByDescending(m => m.Title) : watchedFiltered.OrderBy(m => m.Title)
                }).ToList();
            }
            _watchedDirty = false;
            _logger.LogDebug("[Perf] Refresh: Watched ({Count} items, {ElapsedMs}ms)", watchedFiltered.Count, sw.ElapsedMilliseconds);
            sw.Restart();
        }
    }

    private bool PassesFilters(WatchlistItem item, TabFilterState f)
    {
        int sYear = 0, eYear = 0;
        bool hasStart = int.TryParse(f.StartYear, out sYear);
        bool hasEnd = int.TryParse(f.EndYear, out eYear);
        bool checkType = f.SelectedType != "All";
        bool checkGenre = f.SelectedGenre != "All";
        bool checkSearch = !string.IsNullOrWhiteSpace(f.SearchQuery);

        if (checkType && !item.TitleType.Equals(f.SelectedType, StringComparison.OrdinalIgnoreCase))
            return false;
        
        if (checkGenre)
        {
            var targetBit = EnsureGenreBit(f.SelectedGenre);
            if ((item.GenreMask & targetBit) == 0)
                return false;
        }

        if (hasStart && item.ParsedYear < sYear)
            return false;
        if (hasEnd && item.ParsedYear > eYear)
            return false;
        if (checkSearch && 
            !item.Title.Contains(f.SearchQuery, StringComparison.OrdinalIgnoreCase) && 
            !(item.Director?.Contains(f.SearchQuery, StringComparison.OrdinalIgnoreCase) ?? false))
            return false;

        // Custom Status specific logic
        if (item.Status == WatchlistStatus.Pending)
        {
            if (f.FilterMinVote > 0 || f.FilterMaxVote < 10)
            {
                if (!item.VoteAverage.HasValue) return false;
                if (item.VoteAverage.Value < f.FilterMinVote || item.VoteAverage.Value > f.FilterMaxVote) return false;
            }
        }
        else if (item.Status == WatchlistStatus.Watched)
        {
            var rating = item.Rating20 ?? 0;
            if (rating < f.FilterMinRating20 || rating > f.FilterMaxRating20) return false;
        }

        // Advanced Filtering
        if (f.AdvancedFilter.IsActive)
        {
            if (f.AdvancedFilter.IncludedGenresMask != 0)
            {
                if (f.AdvancedFilter.GenreLogic == GenreLogic.All)
                {
                    // AND: (itemMask & filterMask) == filterMask
                    if ((item.GenreMask & f.AdvancedFilter.IncludedGenresMask) != f.AdvancedFilter.IncludedGenresMask)
                        return false;
                }
                else
                {
                    // ANY: (itemMask & filterMask) != 0
                    if ((item.GenreMask & f.AdvancedFilter.IncludedGenresMask) == 0)
                        return false;
                }
            }

            if (f.AdvancedFilter.ExcludedGenresMask != 0)
            {
                // EXCLUDE: (itemMask & excludeMask) != 0 means it should be dropped
                if ((item.GenreMask & f.AdvancedFilter.ExcludedGenresMask) != 0)
                    return false;
            }

            if (f.AdvancedFilter.IncludedTypes.Any())
            {
                if (!f.AdvancedFilter.IncludedTypes.Contains(item.TitleType))
                    return false;
            }

            if (f.AdvancedFilter.ExcludedTypes.Any())
            {
                if (f.AdvancedFilter.ExcludedTypes.Contains(item.TitleType))
                    return false;
            }

            if (!string.IsNullOrEmpty(f.AdvancedFilter.TitleSearch) && 
                !item.Title.Contains(f.AdvancedFilter.TitleSearch, StringComparison.OrdinalIgnoreCase) && 
                !(item.Director?.Contains(f.AdvancedFilter.TitleSearch, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;

            if (f.AdvancedFilter.MinYear.HasValue && item.ParsedYear < f.AdvancedFilter.MinYear.Value) return false;
            if (f.AdvancedFilter.MaxYear.HasValue && item.ParsedYear > f.AdvancedFilter.MaxYear.Value) return false;

            if (f.AdvancedFilter.MinUserRating.HasValue && (item.Rating20 ?? 0) < f.AdvancedFilter.MinUserRating.Value) return false;
            if (f.AdvancedFilter.MaxUserRating.HasValue && (item.Rating20 ?? 100) > f.AdvancedFilter.MaxUserRating.Value) return false;

            if (f.AdvancedFilter.MinTmdbRating.HasValue && (item.VoteAverage ?? 0) < f.AdvancedFilter.MinTmdbRating.Value) return false;
            if (f.AdvancedFilter.MaxTmdbRating.HasValue && (item.VoteAverage ?? 10) > f.AdvancedFilter.MaxTmdbRating.Value) return false;

            if (f.AdvancedFilter.UnratedOnly && item.Rating20.HasValue) return false;

            if (f.AdvancedFilter.LikeFilter != LikeFilter.Any)
            {
                if (f.AdvancedFilter.LikeFilter == LikeFilter.Liked && item.IsLiked != true) return false;
                if (f.AdvancedFilter.LikeFilter == LikeFilter.Disliked && item.IsLiked != false) return false;
                if (f.AdvancedFilter.LikeFilter == LikeFilter.None && item.IsLiked.HasValue) return false;
            }
            
            if (f.AdvancedFilter.MinRuntime.HasValue || f.AdvancedFilter.MaxRuntime.HasValue)
            {
                int r = item.Runtime ?? 0;
                if (r <= 0) return false; // Exclude items with no runtime known
                if (f.AdvancedFilter.MinRuntime.HasValue && r < f.AdvancedFilter.MinRuntime.Value) return false;
                if (f.AdvancedFilter.MaxRuntime.HasValue && r > f.AdvancedFilter.MaxRuntime.Value) return false;
            }
        }

        return true;
    }

    public WatchlistService(HttpClient http, LocalStorageService storage, IConfiguration config, IJSRuntime js, Microsoft.AspNetCore.Components.NavigationManager nav, ILogger<WatchlistService> logger)
    {
        _http = http;
        _storage = storage;
        _config = config;
        _js = js;
        _nav = nav;
        _logger = logger;
    }

    public async Task InitializeAsync()
    {
        if (_initializeTask != null)
        {
            await _initializeTask;
            return;
        }

        _initializeTask = InitializeCoreAsync();
        await _initializeTask;
    }

    private async Task InitializeCoreAsync()
    {
        var _sw = System.Diagnostics.Stopwatch.StartNew();
        var _lap = System.Diagnostics.Stopwatch.StartNew();
        void LogStep(string label)
        {
            _logger.LogDebug("[INIT] {Label,-45} {LapMs,6} ms   (total: {TotalMs} ms)", label, _lap.ElapsedMilliseconds, _sw.ElapsedMilliseconds);
            _lap.Restart();
        }

        _logger.LogDebug("[INIT] ── Loading started ──────────────────────────────");
        try
        {
            _ratingSystem = await _storage.GetAsync<RatingSystem>("rating_system");
            LogStep("GetAsync: rating_system");

            var savedSlim = await _storage.GetCompressedListAsync<WatchlistItemSlim>("my_movie_list_slim");
            LogStep($"GetCompressedListAsync: my_movie_list_slim ({savedSlim?.Count ?? 0} items)");

            var savedDetails = await _storage.GetCompressedAsync<Dictionary<string, WatchlistItemDetails>>("my_movie_details");
            _detailsStore = savedDetails ?? new();
            LogStep($"GetCompressedAsync: my_movie_details ({_detailsStore.Count} entries)");

            if (savedSlim != null && savedSlim.Count > 0)
            {
                Items = savedSlim.Select(s =>
                {
                    _detailsStore.TryGetValue(s.ImdbId, out var det);
                    var item = new WatchlistItem
                    {
                        ImdbId        = s.ImdbId,
                        Title         = s.Title,
                        TitleType     = s.TitleType,
                        Year          = s.Year,
                        Genres        = s.Genres,
                        Director      = s.Director,
                        PosterPath    = s.PosterPath,
                        ParsedYear    = s.ParsedYear,
                        Status        = s.Status,
                        CurrentSeason = s.CurrentSeason,
                        CurrentEpisode= s.CurrentEpisode,
                        DateAdded     = s.DateAdded,
                        UserRating    = s.UserRating,
                        Rating20      = s.Rating20,
                        IsLiked       = s.IsLiked,
                        TmdbId        = s.TmdbId,
                        Runtime       = s.Runtime,
                        OriginalTitle = det?.OriginalTitle,
                        Overview      = det?.Overview,
                        VoteAverage   = det?.VoteAverage,
                        Collection    = s.Collection
                    };
                    // ParsedYear migration
                    if (item.ParsedYear == 0 && !string.IsNullOrEmpty(item.Year))
                    {
                        var yearDigits = new string(item.Year.TakeWhile(char.IsDigit).ToArray());
                        int.TryParse(yearDigits, out int parsed);
                        item.ParsedYear = parsed;
                    }
                    // UserRating migration
                    if (item.Rating20 == null && item.UserRating != null)
                        item.Rating20 = item.UserRating * 2;

                    item.GenreMask = GetMaskForGenres(item.GenresList);
                    return item;
                }).ToList();
                LogStep("Reconstruct Items from slim + details");

                // Background Migration: Populate TmdbId and Runtime from details
                _ = Task.Run(async () => {
                    bool changed = false;
                    int migratedCount = 0;
                    foreach(var item in Items) {
                        if (migratedCount >= 40) break; // Limit per session to prevent API spam
                        if (!item.TmdbId.HasValue || !item.Runtime.HasValue) {
                            var d = await GetTmdbDetailsByImdbIdAsync(item.ImdbId);
                            if (d != null) {
                                item.TmdbId = d.Id;
                                item.Runtime = d.Runtime;
                                changed = true;
                                migratedCount++;
                                await Task.Delay(250); // Be nice to the TMDB API
                            }
                        }
                    }
                    if (changed) await PersistAsync();
                });
            }

            RefreshCalculatedLists();
            LogStep("RefreshCalculatedLists");

            OnStateChanged?.Invoke();
            LogStep("OnStateChanged (first render)");

            StartGenreMapLoadIfNeeded();
            LogStep("StartGenreMapLoadIfNeeded (fire-and-forget)");

            _enableSearchHistory = await _storage.GetAsync<bool>("enable_search_history");
            LogStep("GetAsync: enable_search_history");

            _tmdbApiKey = await _storage.GetAsync<string>("tmdb_apikey") ?? _config["TmdbApiKey"] ?? "";
            LogStep("GetAsync: tmdb_apikey");

            SearchHistory = await _storage.GetAsync<List<string>>("search_history") ?? new();
            LogStep("GetAsync: search_history");

            Collections = await _storage.GetAsync<List<CustomCollection>>("my_custom_collections") ?? new();
            LogStep("GetAsync: my_custom_collections");

        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[INIT] Initialization failed");
        }
        finally
        {
            IsInitializing = false;
            _sw.Stop();
            _logger.LogDebug("[INIT] ── Total init time: {ElapsedMs} ms ─────────────────", _sw.ElapsedMilliseconds);
            OnStateChanged?.Invoke();
        }
    }

    private void StartGenreMapLoadIfNeeded()
    {
        if (_genreMapLoadStarted)
        {
            return;
        }

        _genreMapLoadStarted = true;
        _ = LoadGenreMapAsync();
    }

    private async Task LoadGenreMapAsync()
    {
        await FetchGenreMapAsync();
        OnStateChanged?.Invoke();
    }

    private async Task FetchGenreMapAsync()
    {
        var apiKey = TmdbApiKey;
        try
        {
            var movieGenres = await _http.GetFromJsonAsync<TmdbGenreListResponse>($"https://api.themoviedb.org/3/genre/movie/list?api_key={apiKey}");
            var tvGenres = await _http.GetFromJsonAsync<TmdbGenreListResponse>($"https://api.themoviedb.org/3/genre/tv/list?api_key={apiKey}");

            if (movieGenres != null)
                foreach (var g in movieGenres.Genres) _genreMap[g.Id] = g.Name;
            
            if (tvGenres != null)
                foreach (var g in tvGenres.Genres) _genreMap[g.Id] = g.Name;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Genre map fetch error");
        }
    }

    public string GetGenreNames(List<int>? ids)
    {
        if (ids == null || !ids.Any()) return "";
        return string.Join(", ", ids.Select(id => _genreMap.TryGetValue(id, out var name) ? name : "").Where(n => !string.IsNullOrEmpty(n)));
    }

    public async Task UpdateListAsync(List<WatchlistItem> newList)
    {
        Items = newList;
        ScheduleSave();
        NotifyStateChanged();
    }

    public async Task UpdateListAndCollectionsAsync(List<WatchlistItem> newList, List<CustomCollection> newCollections)
    {
        Items = newList ?? new();
        Collections = newCollections ?? new();
        ScheduleSave();
        await _storage.SaveAsync("my_custom_collections", Collections);
        NotifyStateChanged();
    }

    private async Task SaveNowAsync()
    {
        _saveDebounceCts?.Cancel();
        _saveDebounceCts?.Dispose();
        _saveDebounceCts = null;
        await PersistAsync();
    }

    private void ScheduleSave()
    {
        _saveDebounceCts?.Cancel();
        _saveDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _saveDebounceCts = cts;
        _ = DebouncedSaveAsync(cts.Token);
    }

    private async Task DebouncedSaveAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1000, token);
            await PersistAsync();
        }
        catch (OperationCanceledException)
        {
            // Expected when a newer save supersedes this one.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Save to IndexedDB failed");
        }
    }

    private void DebounceSearchRefresh()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        _ = DebouncedSearchRefreshAsync(cts.Token);
    }

    private async Task DebouncedSearchRefreshAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_searchDebounceDelay, token);
            NotifyStateChanged();
        }
        catch (OperationCanceledException)
        {
            // Expected while user is still typing.
        }
    }

    public IEnumerable<WatchlistItem> WatchingItems => _watchingCached;
    public IEnumerable<WatchlistItem> WatchedItems => _filteredWatchedCached; // Now using filtered cache!
    public IEnumerable<WatchlistItem> FilteredItems => _filteredCached;


    public void ToggleSort(string column)
    {
        if (string.Equals(column, "Random", StringComparison.OrdinalIgnoreCase))
        {
            SortColumn = "Random";
            SortDescending = false;
            CurrentFilters.RandomSeed = Random.Shared.Next(1, int.MaxValue);
            NotifyStateChanged();
            return;
        }

        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = false;
        }
        NotifyStateChanged();
    }

    public async Task<bool> HydrateItemAsync(WatchlistItem item)
    {
        if (string.IsNullOrEmpty(item.ImdbId)) return false;

        var tmdb = await GetTmdbDetailsAsync(item.ImdbId);
        if (tmdb == null) return false;

        item.Title = tmdb.Title;
        item.Year = tmdb.ReleaseDate?.Length >= 4 ? tmdb.ReleaseDate[..4] : item.Year;
        item.Genres = string.Join(", ", tmdb.GenreList?.Select(g => g.Name) ?? Enumerable.Empty<string>());
        
        if (!string.IsNullOrWhiteSpace(tmdb.Overview)) item.Overview = tmdb.Overview;
        if (!string.IsNullOrWhiteSpace(tmdb.PosterPath)) item.PosterPath = tmdb.PosterPath;
        
        item.TmdbId = tmdb.Id;
        item.Runtime = tmdb.Runtime ?? item.Runtime;
        item.VoteAverage = tmdb.VoteAverage;

        if (tmdb.Credits?.Crew != null)
        {
            var director = tmdb.Credits.Crew.FirstOrDefault(c => c.Job == "Director");
            if (director != null) item.Director = director.Name;
        }

        ScheduleSave();
        NotifyStateChanged();
        return true;
    }

    public async Task<TmdbMovie?> GetTmdbDetailsAsync(string imdbId)
    {
        if (_movieCache.TryGetValue(imdbId, out var cachedMovie))
        {
            return cachedMovie;
        }

        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/find/{imdbId}?api_key={apiKey}&external_source=imdb_id";

        try
        {
            var response = await _http.GetFromJsonAsync<TmdbFindResult>(url);
            
            if (response?.MovieResults?.Any() == true) 
            {
                var findMovie = response.MovieResults.First();
                var fullMovie = await GetTmdbDetailsByIdAsync(findMovie.Id, "movie");
                if (fullMovie != null)
                {
                    fullMovie.ImdbId ??= imdbId;
                    _movieCache[imdbId] = fullMovie;
                    return fullMovie;
                }
            }
            
            if (response?.TvResults?.Any() == true)
            {
                var tv = response.TvResults.First();
                var fullTv = await GetTmdbDetailsByIdAsync(tv.Id, "tv");
                if (fullTv != null)
                {
                    fullTv.ImdbId ??= imdbId;
                    _movieCache[imdbId] = fullTv;
                    return fullTv;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TMDB fetch failed for IMDB {ImdbId}", imdbId);
        }
        return null;
    }

    public async Task<TmdbMovie?> GetTmdbBasicDetailsAsync(string imdbId)
    {
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/find/{imdbId}?api_key={apiKey}&external_source=imdb_id";

        try
        {
            var response = await _http.GetFromJsonAsync<TmdbFindResult>(url);

            if (response?.MovieResults?.Any() == true)
            {
                var movie = response.MovieResults.First();
                movie.ImdbId ??= imdbId;
                movie.MediaType = "movie";
                return movie;
            }

            if (response?.TvResults?.Any() == true)
            {
                var tv = response.TvResults.First();
                return new TmdbMovie
                {
                    Id = tv.Id,
                    ImdbId = imdbId,
                    Title = tv.Name,
                    OriginalTitle = tv.OriginalName,
                    Overview = tv.Overview,
                    PosterPath = tv.PosterPath,
                    ReleaseDate = tv.FirstAirDate,
                    VoteAverage = tv.VoteAverage,
                    OriginalLanguage = tv.OriginalLanguage,
                    Status = tv.Status,
                    VoteCount = tv.VoteCount,
                    Popularity = tv.Popularity,
                    GenreList = tv.GenreList,
                    MediaType = "tv"
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TMDB basic details fetch failed for {ImdbId}", imdbId);
        }

        return null;
    }

    public async Task<TmdbMovie?> GetTmdbDetailsByIdAsync(int tmdbId, string mediaType)
    {
        var apiKey = TmdbApiKey;
        try
        {
            var cacheKey = $"{mediaType}:{tmdbId}";
            if (_movieDetailsByIdCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            if (mediaType == "movie")
            {
                var movieUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}?api_key={apiKey}";
                var movie = await _http.GetFromJsonAsync<TmdbMovie>(movieUrl);
                if (movie != null)
                {
                    try
                    {
                        var extUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}/external_ids?api_key={apiKey}";
                        var ext = await _http.GetFromJsonAsync<System.Text.Json.JsonElement>(extUrl);
                        if (ext.ValueKind != System.Text.Json.JsonValueKind.Undefined && ext.TryGetProperty("imdb_id", out var imdbProp))
                        {
                            movie.ImdbId = imdbProp.GetString();
                        }

                        var creditsUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}/credits?api_key={apiKey}";
                        var creditsResponse = await _http.GetFromJsonAsync<TmdbCredits>(creditsUrl);
                        if (creditsResponse != null)
                        {
                            movie.Credits = creditsResponse;
                        }
                        
                        movie.BackdropPaths = await FetchBackdropPathsAsync(tmdbId, "movie");

                        var videosUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}/videos?api_key={apiKey}";
                        var videos = await _http.GetFromJsonAsync<TmdbVideosResponse>(videosUrl);
                        movie.TrailerKey = videos?.Results?.FirstOrDefault(v => v.Site == "YouTube" && v.Type == "Trailer")?.Key;

                        var keywordsUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}/keywords?api_key={apiKey}";
                        var keywordResponse = await _http.GetFromJsonAsync<TmdbKeywordResponse>(keywordsUrl);
                        if (keywordResponse != null)
                        {
                            movie.Keywords = keywordResponse.AllKeywords
                                .Where(k => !string.IsNullOrWhiteSpace(k.Name))
                                .GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
                                .Select(g => g.First())
                                .OrderBy(k => k.Name)
                                .ToList();
                        }

                        var releaseDatesUrl = $"https://api.themoviedb.org/3/movie/{tmdbId}/release_dates?api_key={apiKey}";
                        var releaseDates = await _http.GetFromJsonAsync<TmdbMovieReleaseDatesResponse>(releaseDatesUrl);
                        if (releaseDates != null)
                        {
                            movie.Certifications = releaseDates.Results
                                .Select(region => new TmdbCertification
                                {
                                    Region = region.Region,
                                    Rating = region.ReleaseDates
                                        .Select(r => r.Certification?.Trim())
                                        .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)) ?? ""
                                })
                                .Where(c => !string.IsNullOrWhiteSpace(c.Region) && !string.IsNullOrWhiteSpace(c.Rating))
                                .OrderBy(c => c.Region)
                                .ToList();
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Details enrichment error for movie {TmdbId}", tmdbId);
                    }
                    _movieDetailsByIdCache[cacheKey] = movie;
                    movie.MediaType = "movie";
                    return movie;
                }
            }
            else if (mediaType == "tv")
            {
                var tvUrl = $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={apiKey}";
                var tv = await _http.GetFromJsonAsync<TmdbTvResult>(tvUrl);
                if (tv != null)
                {
                    var movie = new TmdbMovie
                    {
                        Id = tv.Id,
                        Title = tv.Name,
                        OriginalTitle = tv.OriginalName,
                        Overview = tv.Overview,
                        PosterPath = tv.PosterPath,
                        VoteAverage = tv.VoteAverage,
                        ReleaseDate = tv.FirstAirDate,
                        GenreList = tv.GenreList,
                        Runtime = tv.EpisodeRunTime?.FirstOrDefault(),
                        OriginalLanguage = tv.OriginalLanguage,
                        Status = tv.Status,
                        VoteCount = tv.VoteCount,
                        Popularity = tv.Popularity,
                        Seasons = tv.Seasons,
                        MediaType = "tv"
                    };

                    try
                    {
                        var extUrl = $"https://api.themoviedb.org/3/tv/{tmdbId}/external_ids?api_key={apiKey}";
                        var ext = await _http.GetFromJsonAsync<System.Text.Json.JsonElement>(extUrl);
                        if (ext.ValueKind != System.Text.Json.JsonValueKind.Undefined && ext.TryGetProperty("imdb_id", out var imdbProp))
                        {
                            movie.ImdbId = imdbProp.GetString();
                        }

                        var creditsUrl = $"https://api.themoviedb.org/3/tv/{tv.Id}/credits?api_key={apiKey}";
                        var creditsResponse = await _http.GetFromJsonAsync<TmdbCredits>(creditsUrl);
                        if (creditsResponse != null)
                        {
                            movie.Credits = creditsResponse;
                        }
                        
                        movie.BackdropPaths = await FetchBackdropPathsAsync(tv.Id, "tv");

                        var videosUrl = $"https://api.themoviedb.org/3/tv/{tv.Id}/videos?api_key={apiKey}";
                        var videos = await _http.GetFromJsonAsync<TmdbVideosResponse>(videosUrl);
                        movie.TrailerKey = videos?.Results?.FirstOrDefault(v => v.Site == "YouTube" && v.Type == "Trailer")?.Key;

                        var keywordsUrl = $"https://api.themoviedb.org/3/tv/{tv.Id}/keywords?api_key={apiKey}";
                        var keywordResponse = await _http.GetFromJsonAsync<TmdbKeywordResponse>(keywordsUrl);
                        if (keywordResponse != null)
                        {
                            movie.Keywords = keywordResponse.AllKeywords
                                .Where(k => !string.IsNullOrWhiteSpace(k.Name))
                                .GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
                                .Select(g => g.First())
                                .OrderBy(k => k.Name)
                                .ToList();
                        }

                        var ratingsUrl = $"https://api.themoviedb.org/3/tv/{tv.Id}/content_ratings?api_key={apiKey}";
                        var ratings = await _http.GetFromJsonAsync<TmdbTvContentRatingsResponse>(ratingsUrl);
                        if (ratings != null)
                        {
                            movie.Certifications = ratings.Results
                                .Select(r => new TmdbCertification
                                {
                                    Region = r.Region,
                                    Rating = r.Rating?.Trim() ?? ""
                                })
                                .Where(c => !string.IsNullOrWhiteSpace(c.Region) && !string.IsNullOrWhiteSpace(c.Rating))
                                .OrderBy(c => c.Region)
                                .ToList();
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Details enrichment error for TV {TvId}", tv.Id);
                    }
                    _movieDetailsByIdCache[cacheKey] = movie;
                    return movie;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TMDB fetch by ID failed for {TmdbId}", tmdbId);
        }
        return null;
    }

    private async Task<List<string>> FetchBackdropPathsAsync(int tmdbId, string mediaType)
    {
        var imagesUrl = $"https://api.themoviedb.org/3/{mediaType}/{tmdbId}/images?api_key={TmdbApiKey}";
        var images = await _http.GetFromJsonAsync<TmdbImages>(imagesUrl);
        if (images == null) return new();

        // Filter for textless images (Iso6391 is null) to avoid title treatments and logos
        var filtered = images.Backdrops
            .Where(b => string.IsNullOrEmpty(b.Iso6391))
            .OrderByDescending(b => b.VoteAverage)
            .ToList();

        if (!filtered.Any())
            filtered = images.Backdrops.OrderByDescending(b => b.VoteAverage).ToList();

        return filtered.Take(15).Select(b => b.FilePath).ToList();
    }

    private static bool IsPseudoTmdbId(string? id) =>
        !string.IsNullOrEmpty(id) && (id.StartsWith("movie-") || id.StartsWith("tv-"));

    /// <summary>
    /// Cheapest TMDB record for a list item that still carries Id + MediaType: already-loaded details
    /// when available, otherwise a single lookup (real IMDb id) or a local stub ("movie-123" pseudo id).
    /// </summary>
    private async Task<TmdbMovie?> ResolveTmdbMovieAsync(WatchlistItem item)
    {
        var id = item.ImdbId;
        if (string.IsNullOrEmpty(id)) return null;

        if (_movieCache.TryGetValue(id, out var cachedMovie)) return cachedMovie;

        if (!IsPseudoTmdbId(id)) return await GetTmdbBasicDetailsAsync(id);

        // Search/discovery items carry a "movie-123" / "tv-456" pseudo id.
        var parts = id.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var tmdbId)) return null;
        if (_movieDetailsByIdCache.TryGetValue($"{parts[0]}:{tmdbId}", out var cachedById)) return cachedById;

        return new TmdbMovie
        {
            Id = tmdbId,
            MediaType = parts[0],
            Title = item.Title ?? "",
            OriginalTitle = item.OriginalTitle,
            Overview = item.Overview ?? "",
            PosterPath = item.PosterPath,
            ReleaseDate = item.Year,
            VoteAverage = item.VoteAverage ?? 0
        };
    }

    /// <summary>Backdrop images for a title; fetches only the images endpoint when the full details aren't loaded.</summary>
    private async Task<List<string>> GetBackdropPathsAsync(TmdbMovie movie)
    {
        if (movie.BackdropPaths.Count > 0) return movie.BackdropPaths;

        var mediaType = NormalizeMediaType(movie.MediaType, movie);
        var cacheKey = $"{mediaType}:{movie.Id}";
        if (_movieDetailsByIdCache.TryGetValue(cacheKey, out var cachedById) && cachedById.BackdropPaths.Count > 0)
            return cachedById.BackdropPaths;
        if (_backdropPathsCache.TryGetValue(cacheKey, out var cachedPaths))
            return cachedPaths;

        try
        {
            var paths = await FetchBackdropPathsAsync(movie.Id, mediaType);
            _backdropPathsCache[cacheKey] = paths;
            return paths;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TMDB images fetch failed for {MediaType} {TmdbId}", mediaType, movie.Id);
            return new();
        }
    }

    // Global image gallery (lightbox) state, rendered once by GalleryHost in the layout
    public IReadOnlyList<string> GalleryPaths { get; private set; } = Array.Empty<string>();
    public int GalleryIndex { get; private set; }
    public bool IsGalleryOpen { get; private set; }
    /// <summary>The list item the gallery was opened for.</summary>
    public WatchlistItem? GalleryItem { get; private set; }
    /// <summary>TMDB record of the gallery title; may be a partial record until the full details arrive.</summary>
    public TmdbMovie? GalleryMovie { get; private set; }
    /// <summary>Real IMDb id of the gallery title; null while it is still being resolved for search/discovery items.</summary>
    public string? GalleryImdbId { get; private set; }
    public bool IsGalleryImdbIdLoading { get; private set; }
    /// <summary>True when the side panel is open because the gallery's info toggle opened it.</summary>
    public bool IsGalleryInfoPanelOpen => IsSidePanelOpen && _galleryPanelActive;
    public event Action? OnGalleryChanged;
    private int _galleryRequestId;
    private bool _galleryPanelActive;
    private Func<Task>? _galleryShowDetails;

    /// <summary>
    /// Opens the gallery with the item's images. Returns false when there is nothing to show.
    /// <paramref name="showDetails"/> is how the caller normally opens the info panel for this item.
    /// </summary>
    public async Task<bool> OpenGalleryAsync(WatchlistItem item, Func<Task>? showDetails = null)
    {
        var requestId = ++_galleryRequestId;
        var movie = await ResolveTmdbMovieAsync(item);
        var paths = movie == null ? new List<string>() : await GetBackdropPathsAsync(movie);

        // A newer request (or a close) happened while this one was loading.
        if (requestId != _galleryRequestId) return true;
        if (movie == null || paths.Count == 0) return false;

        GalleryItem = item;
        GalleryMovie = movie;
        GalleryImdbId = IsPseudoTmdbId(item.ImdbId) ? movie.ImdbId : item.ImdbId;
        _galleryShowDetails = showDetails;
        _galleryPanelActive = IsSidePanelOpen && SelectedItem == item;
        GalleryPaths = paths;
        GalleryIndex = 0;
        IsGalleryOpen = true;
        IsGalleryImdbIdLoading = string.IsNullOrEmpty(GalleryImdbId);
        OnGalleryChanged?.Invoke();

        if (IsGalleryImdbIdLoading) _ = ResolveGalleryImdbIdAsync(requestId, movie);
        return true;
    }

    // Search/discovery items only know their TMDB id; the details page link and library lookup need the IMDb id.
    private async Task ResolveGalleryImdbIdAsync(int requestId, TmdbMovie movie)
    {
        var details = await GetTmdbDetailsByIdAsync(movie.Id, NormalizeMediaType(movie.MediaType, movie));
        if (requestId != _galleryRequestId) return;

        // Some TMDB titles have no IMDb id at all; the loading flag still has to clear.
        IsGalleryImdbIdLoading = false;
        if (details != null)
        {
            GalleryMovie = details;
            GalleryImdbId = details.ImdbId;
        }
        OnGalleryChanged?.Invoke();
    }

    public async Task ToggleGalleryInfoPanelAsync()
    {
        var item = GalleryItem;
        if (item == null) return;

        if (IsGalleryInfoPanelOpen)
        {
            CloseSidePanel();
            return;
        }

        _galleryPanelActive = true;
        if (_galleryShowDetails != null) await _galleryShowDetails();
        else await ShowDetailsAsync(item);
    }

    public void SetGalleryIndex(int index)
    {
        if (GalleryPaths.Count == 0) return;
        GalleryIndex = Math.Clamp(index, 0, GalleryPaths.Count - 1);
        OnGalleryChanged?.Invoke();
    }

    public void CloseGallery()
    {
        _galleryRequestId++;
        if (!IsGalleryOpen) return;
        IsGalleryOpen = false;
        GalleryItem = null;
        GalleryMovie = null;
        GalleryImdbId = null;
        IsGalleryImdbIdLoading = false;
        _galleryShowDetails = null;
        _galleryPanelActive = false;
        OnGalleryChanged?.Invoke();
    }

    public async Task<List<TmdbEpisode>> GetTmdbEpisodesAsync(int tvId, int seasonNumber)
    {
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/tv/{tvId}/season/{seasonNumber}?api_key={apiKey}";
        try
        {
            var res = await _http.GetFromJsonAsync<TmdbSeason>(url);
            return res?.Episodes ?? new();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TMDB episodes fetch failed for TV {TvId} S{Season}", tvId, seasonNumber);
            return new();
        }
    }

    public async Task<TmdbMovie?> GetTmdbDetailsByImdbIdAsync(string imdbId)
    {
        if (string.IsNullOrEmpty(imdbId) || imdbId.StartsWith("movie-") || imdbId.StartsWith("tv-")) return null;
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/find/{imdbId}?api_key={apiKey}&external_source=imdb_id";
        try
        {
            var res = await _http.GetFromJsonAsync<TmdbFindResult>(url);
            var m = res?.MovieResults?.FirstOrDefault();
            if (m != null) return await GetTmdbDetailsByIdAsync(m.Id, "movie");
            var t = res?.TvResults?.FirstOrDefault();
            if (t != null) return await GetTmdbDetailsByIdAsync(t.Id, "tv");
        }
        catch (Exception ex) { _logger.LogDebug(ex, "TMDB find by IMDB ID failed for {ImdbId}", imdbId); }
        return null;
    }

    public async Task<List<TmdbCast>> SearchTmdbPeopleAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new();
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/search/person?api_key={apiKey}&query={Uri.EscapeDataString(query)}";
        try
        {
            var res = await _http.GetFromJsonAsync<TmdbPersonSearchResponse>(url);
            return res?.Results?.Select(r => new TmdbCast { Id = r.Id, Name = r.Name, ProfilePath = r.ProfilePath }).ToList() ?? new();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "TMDB person search failed for query '{Query}'", query); return new(); }
    }

    public async Task<List<TmdbSearchResultItem>> SearchTmdbMultiAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new();
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/search/multi?api_key={apiKey}&query={Uri.EscapeDataString(query)}&include_adult=false";
        try
        {
            var res = await _http.GetFromJsonAsync<TmdbSearchResponse>(url);
            return res?.Results?.Where(r => r.MediaType == "movie" || r.MediaType == "tv").ToList() ?? new();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "TMDB multi search failed for query '{Query}'", query); return new(); }
    }

    public async Task<HashSet<int>> GetPersonCreditsIdsAsync(int personId)
    {
        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/person/{personId}/combined_credits?api_key={apiKey}";
        try
        {
            var res = await _http.GetFromJsonAsync<TmdbPersonCombinedCredits>(url);
            var ids = new HashSet<int>();
            if (res != null)
            {
                foreach (var c in res.Cast) ids.Add(c.Id);
                foreach (var c in res.Crew) ids.Add(c.Id);
            }
            return ids;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "TMDB person credits failed for person {PersonId}", personId); return new(); }
    }

    public async Task<TmdbCollection?> GetTmdbCollectionAsync(int collectionId)
    {
        if (_collectionCache.TryGetValue(collectionId, out var cached)) return cached;

        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/collection/{collectionId}?api_key={apiKey}";
        try
        {
            var col = await _http.GetFromJsonAsync<TmdbCollection>(url);
            if (col != null)
            {
                _collectionCache[collectionId] = col;
                return col;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "TMDB collection {CollectionId} fetch failed", collectionId); }
        return null;
    }

    public async Task<string?> ResolveImdbIdAsync(string title, int? year)
    {
        var apiKey = TmdbApiKey;
        var query = System.Uri.EscapeDataString(title);
        var url = $"https://api.themoviedb.org/3/search/multi?api_key={apiKey}&query={query}";
        if (year.HasValue) url += $"&year={year.Value}&first_air_date_year={year.Value}";

        try
        {
            var searchResult = await _http.GetFromJsonAsync<TmdbSearchResult>(url);
            var first = searchResult?.Results?.FirstOrDefault(r => r.MediaType == "movie" || r.MediaType == "tv");
            
            if (first != null)
            {
                var extUrl = $"https://api.themoviedb.org/3/{first.MediaType}/{first.Id}/external_ids?api_key={apiKey}";
                var extIds = await _http.GetFromJsonAsync<TmdbExternalIds>(extUrl);
                return extIds?.ImdbId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Resolve IMDb ID failed for title '{Title}'", title);
        }
        return null;
    }

    public async Task UpdateStatusAsync(WatchlistItem item, WatchlistStatus status)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing != null)
        {
            existing.Status = status;
            existing.DateAdded = DateTime.Now;
            if (status == WatchlistStatus.Watching && existing.TitleType.Contains("TV", StringComparison.OrdinalIgnoreCase))
            {
                existing.CurrentSeason ??= 1;
                existing.CurrentEpisode ??= 1;
            }
            await UpdateListAsync(Items);
        }
    }

    public async Task ClearAllDataAsync()
    {
        Items.Clear();
        _detailsStore.Clear();
        await PersistAsync();
        NotifyStateChanged();
    }

    private async Task PersistAsync()
    {
        var slim = Items.Select(i => new WatchlistItemSlim
        {
            ImdbId         = i.ImdbId,
            Title          = i.Title,
            TitleType      = i.TitleType,
            Year           = i.Year,
            Genres         = i.Genres,
            Director       = i.Director,
            PosterPath     = i.PosterPath,
            ParsedYear     = i.ParsedYear,
            Status         = i.Status,
            CurrentSeason  = i.CurrentSeason,
            CurrentEpisode = i.CurrentEpisode,
            DateAdded      = i.DateAdded,
            UserRating     = i.UserRating,
            Rating20       = i.Rating20,
            IsLiked        = i.IsLiked,
            TmdbId         = i.TmdbId,
            Runtime        = i.Runtime,
            Collection     = i.Collection
        }).ToList();

        // Merge any runtime-populated detail fields back into the details store
        foreach (var item in Items)
        {
            if (!string.IsNullOrEmpty(item.Overview) || item.VoteAverage.HasValue || !string.IsNullOrEmpty(item.OriginalTitle))
            {
                _detailsStore[item.ImdbId] = new WatchlistItemDetails
                {
                    ImdbId       = item.ImdbId,
                    OriginalTitle= item.OriginalTitle,
                    Overview     = item.Overview,
                    VoteAverage  = item.VoteAverage,
                };
            }
        }

        await _storage.SaveCompressedListAsync("my_movie_list_slim", slim);
        await _storage.SaveCompressedAsync("my_movie_details", _detailsStore);
        await _storage.SaveAsync("my_custom_collections", Collections);
        OnLibraryPersisted?.Invoke();
    }

    public async Task UpdateRatingAsync(WatchlistItem item, int? rating100)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing != null)
        {
            existing.Rating20 = rating100;
            // Sync legacy field for backward compatibility (0-10)
            existing.UserRating = rating100.HasValue ? (int)Math.Round(rating100.Value / 10.0) : null;
            await UpdateListAsync(Items);
        }
    }

    /// <summary>Cycles through: null → true → false → null.</summary>
    public async Task ToggleLikeAsync(WatchlistItem item)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing == null) return;
        existing.IsLiked = existing.IsLiked switch { null => true, true => false, false => null };
        item.IsLiked = existing.IsLiked;
        await UpdateListAsync(Items);
    }

    public async Task SetLikeAsync(WatchlistItem item, bool? liked)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing == null) return;
        existing.IsLiked = liked;
        item.IsLiked = liked;
        await UpdateListAsync(Items);
    }

    public async Task UpdateProgressAsync(WatchlistItem item, int? season, int? episode)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing != null)
        {
            existing.CurrentSeason = season;
            existing.CurrentEpisode = episode;
            
            // Fast refresh: only internal counter and Watching list
            RefreshWatchingCache();
            NotifyStateChanged(fullRefresh: false);
            
            // Debounced save to disk
            ScheduleSave();
        }
    }

    public async Task<WatchlistItem?> AddFromTmdbAsync(TmdbMovie movie, WatchlistStatus status, string? imdbId = null)
    {
        if (movie == null) return null;

        var resolvedImdbId = imdbId ?? movie.ImdbId;

        if (string.IsNullOrWhiteSpace(resolvedImdbId) && movie.Id > 0)
        {
            var mediaType = NormalizeMediaType(movie.MediaType, movie);
            var detailsForId = await GetTmdbDetailsByIdAsync(movie.Id, mediaType);
            resolvedImdbId = detailsForId?.ImdbId;
            movie = detailsForId ?? movie;
        }

        if (string.IsNullOrWhiteSpace(resolvedImdbId))
        {
            return null;
        }

        var existing = Items.FirstOrDefault(i => i.ImdbId == resolvedImdbId);
        if (existing != null)
        {
            ApplyMovieDataToItem(existing, movie, status);
            await UpdateListAsync(Items);
            if (NeedsLibraryHydration(movie))
            {
                _ = HydrateLibraryItemInBackgroundAsync(existing, movie, resolvedImdbId);
            }
            return existing;
        }

        var newItem = new WatchlistItem
        {
            ImdbId = resolvedImdbId
        };

        ApplyMovieDataToItem(newItem, movie, status);
        await AddItemAsync(newItem);
        if (NeedsLibraryHydration(movie))
        {
            _ = HydrateLibraryItemInBackgroundAsync(newItem, movie, resolvedImdbId);
        }
        return newItem;
    }

    public async Task AddItemAsync(WatchlistItem item)
    {
        if (!Items.Any(i => i.ImdbId == item.ImdbId))
        {
            if (item.DateAdded == default) item.DateAdded = DateTime.Now;
            Items.Add(item);
            await UpdateListAsync(Items);
        }
    }

    public async Task AddToWatchlistAsync(WatchlistItem item)
    {
        await AddItemAsync(item);
    }

    public async Task RemoveItemAsync(WatchlistItem item)
    {
        var toRemove = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (toRemove != null)
        {
            Items.Remove(toRemove);
            await UpdateListAsync(Items);
        }
    }

    public async Task RemoveFromWatchlistAsync(WatchlistItem item)
    {
        await RemoveItemAsync(item);
    }

    public async Task UpdateItemAsync(WatchlistItem item)
    {
        var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
        if (existing != null)
        {
            existing.Status = item.Status;
            existing.CurrentSeason = item.CurrentSeason;
            existing.CurrentEpisode = item.CurrentEpisode;
            existing.UserRating = item.UserRating;
            existing.Rating20 = item.Rating20;
            await UpdateListAsync(Items);
        }
    }

    public async Task RemoveFromWatchlistByImdbIdAsync(string imdbId)
    {
        var toRemove = Items.FirstOrDefault(i => i.ImdbId == imdbId);
        if (toRemove != null)
        {
            Items.Remove(toRemove);
            await UpdateListAsync(Items);
        }
    }

    public bool IsInWatchlist(string? imdbId) => !string.IsNullOrEmpty(imdbId) && Items.Any(i => i.ImdbId == imdbId);

    private bool NeedsLibraryHydration(TmdbMovie movie)
    {
        return
            string.IsNullOrWhiteSpace(movie.ImdbId) ||
            movie.Runtime == null ||
            string.IsNullOrWhiteSpace(movie.Overview) ||
            movie.Credits?.Crew == null ||
            movie.GenreList == null ||
            movie.GenreList.Count == 0;
    }

    private async Task HydrateLibraryItemInBackgroundAsync(WatchlistItem item, TmdbMovie seedMovie, string imdbId)
    {
        try
        {
            TmdbMovie? hydrated = null;

            if (seedMovie.Id > 0)
            {
                var mediaType = NormalizeMediaType(seedMovie.MediaType, seedMovie);
                hydrated = await GetTmdbDetailsByIdAsync(seedMovie.Id, mediaType);
                if (hydrated != null)
                {
                    hydrated.ImdbId ??= imdbId;
                }
            }

            if (hydrated == null && !string.IsNullOrWhiteSpace(imdbId))
            {
                hydrated = await GetTmdbDetailsAsync(imdbId);
            }

            if (hydrated == null) return;

            var existing = Items.FirstOrDefault(i => i.ImdbId == item.ImdbId);
            if (existing == null) return;

            ApplyMovieDataToItem(existing, hydrated, existing.Status);
            await UpdateListAsync(Items);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Background hydrate failed for '{Title}'", item.Title);
        }
    }

    private void ApplyMovieDataToItem(WatchlistItem item, TmdbMovie movie, WatchlistStatus status)
    {
        var normalizedImdbId = movie.ImdbId ?? item.ImdbId;
        if (!string.IsNullOrWhiteSpace(normalizedImdbId))
        {
            item.ImdbId = normalizedImdbId;
        }

        item.Title = movie.Title;
        item.OriginalTitle = !string.IsNullOrWhiteSpace(movie.OriginalTitle) &&
            !string.Equals(movie.OriginalTitle, movie.Title, StringComparison.OrdinalIgnoreCase)
            ? movie.OriginalTitle
            : null;
        item.TitleType = GetTitleType(movie);
        item.Year = movie.ReleaseDate ?? item.Year ?? "";
        item.ParsedYear = ParseYear(item.Year);
        item.Genres = string.Join(", ", movie.GenreList?.Select(g => g.Name).Where(n => !string.IsNullOrWhiteSpace(n)) ?? Enumerable.Empty<string>());
        item.RefreshGenresList();
        item.Director = movie.Credits?.Crew?.FirstOrDefault(c => c.Job == "Director")?.Name ?? item.Director;
        item.Status = status;
        item.PosterPath = movie.PosterPath ?? item.PosterPath;
        item.TmdbId = movie.Id > 0 ? movie.Id : item.TmdbId;
        item.Runtime = movie.Runtime ?? item.Runtime;
        item.VoteAverage = movie.VoteAverage > 0 ? movie.VoteAverage : item.VoteAverage;
        item.Overview = !string.IsNullOrWhiteSpace(movie.Overview) ? movie.Overview : item.Overview;
        item.Collection = movie.Collection ?? item.Collection;

        if (status == WatchlistStatus.Watching && item.TitleType.Contains("TV", StringComparison.OrdinalIgnoreCase))
        {
            item.CurrentSeason ??= 1;
            item.CurrentEpisode ??= 1;
        }
        else if (status != WatchlistStatus.Watching)
        {
            item.CurrentSeason = item.TitleType.Contains("TV", StringComparison.OrdinalIgnoreCase) ? item.CurrentSeason : null;
            item.CurrentEpisode = item.TitleType.Contains("TV", StringComparison.OrdinalIgnoreCase) ? item.CurrentEpisode : null;
        }

        if (!string.IsNullOrWhiteSpace(item.ImdbId))
        {
            _detailsStore[item.ImdbId] = new WatchlistItemDetails
            {
                ImdbId = item.ImdbId,
                OriginalTitle = item.OriginalTitle,
                Overview = item.Overview,
                VoteAverage = item.VoteAverage
            };
        }
    }

    private static int ParseYear(string? releaseDate)
    {
        if (string.IsNullOrWhiteSpace(releaseDate)) return 0;
        return int.TryParse(releaseDate.Split('-')[0], out var year) ? year : 0;
    }

    private static string NormalizeMediaType(string? mediaType, TmdbMovie movie)
    {
        if (string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase)) return "tv";
        if (string.Equals(mediaType, "movie", StringComparison.OrdinalIgnoreCase)) return "movie";
        return movie.Seasons?.Any() == true ? "tv" : "movie";
    }

    private static string GetTitleType(TmdbMovie movie)
    {
        return NormalizeMediaType(movie.MediaType, movie) == "tv" ? "TV Series" : "Movie";
    }

    public bool IsInWatchlistFuzzy(string title, string? year)
    {
        return Items.Any(i => i.Title.Equals(title, StringComparison.OrdinalIgnoreCase) && 
                              (string.IsNullOrEmpty(year) || i.Year.Contains(year)));
    }

    public void ToggleWatchingSort(string column)
    {
        if (WatchingSortColumn == column)
        {
            WatchingSortDescending = !WatchingSortDescending;
        }
        else
        {
            WatchingSortColumn = column;
            WatchingSortDescending = (column == "DateAdded" || column == "Year");
        }
        NotifyStateChanged();
    }

    public void ToggleWatchedSort(string column)
    {
        if (string.Equals(column, "Random", StringComparison.OrdinalIgnoreCase))
        {
            WatchedSortColumn = "Random";
            WatchedSortDescending = false;
            _tabFilters["watched"].RandomSeed = Random.Shared.Next(1, int.MaxValue);
            NotifyStateChanged();
            return;
        }

        if (WatchedSortColumn == column)
        {
            WatchedSortDescending = !WatchedSortDescending;
        }
        else
        {
            WatchedSortColumn = column;
            WatchedSortDescending = (column == "DateAdded" || column == "Year" || column == "Rating");
        }
        NotifyStateChanged();
    }

    // Modal Control
    public async Task ShowDetailsAsync(WatchlistItem item)
    {
        if (_showDetailsInProgress && SelectedItem == item) return;
        _showDetailsInProgress = true;

        try
        {
            SelectedItem = item;
            SelectedMovie = new TmdbMovie 
            { 
                Title = item.Title, 
                OriginalTitle = item.OriginalTitle,
                ReleaseDate = item.Year,
                Overview = item.Overview ?? "",
                PosterPath = item.PosterPath,
                GenreList = item.GenresList.Select(g => new TmdbGenre { Name = g }).ToList()
            };

            IsModalOpen = false;
            IsSidePanelOpen = true; // Always open SidePanel

            IsLoadingDetails = true;
            NotifyStateChanged(fullRefresh: false);

            try { _lastIsMobile = await _js.InvokeAsync<bool>("uiHelpers.isMobile"); } catch { }

            var details = await GetTmdbDetailsAsync(item.ImdbId);
            if (details != null && SelectedItem == item)
            {
                SelectedMovie = details;
                await HydrateMissingMetadataAsync(item, details);
                IsLoadingDetails = false;
                NotifyStateChanged(fullRefresh: false);
            }
        }
        finally
        {
            _showDetailsInProgress = false;
        }
    }

    private async Task<bool> HydrateMissingMetadataAsync(WatchlistItem listItem, TmdbMovie details)
    {
        bool changed = false;
        
        if (string.IsNullOrEmpty(listItem.Overview) && !string.IsNullOrEmpty(details.Overview)) { listItem.Overview = details.Overview; changed = true; }
        if (string.IsNullOrEmpty(listItem.Genres) && details.GenreList.Any()) { listItem.Genres = string.Join(", ", details.GenreList.Select(g => g.Name)); changed = true; }
        if (string.IsNullOrEmpty(listItem.Director) && details.Credits?.Crew?.Any(c => c.Job == "Director") == true) { listItem.Director = details.Credits.Crew.First(c => c.Job == "Director").Name; changed = true; }
        if (string.IsNullOrEmpty(listItem.PosterPath) && !string.IsNullOrEmpty(details.PosterPath)) { listItem.PosterPath = details.PosterPath; changed = true; }
        if (!listItem.VoteAverage.HasValue && details.VoteAverage > 0) { listItem.VoteAverage = details.VoteAverage; changed = true; }
        
        if (changed)
        {
            await UpdateListAsync(Items);
            NotifyStateChanged(fullRefresh: false);
        }
        
        return changed;
    }


    public async Task ShowDetailsAsync(TmdbSearchResultItem searchItem)
    {
        if (_showDetailsInProgress) return;
        _showDetailsInProgress = true;

        try
        {
            var tempItem = new WatchlistItem
            {
                ImdbId = "",
                Title = searchItem.DisplayTitle,
                OriginalTitle = searchItem.DisplayOriginalTitle,
                Year = searchItem.DisplayDate,
                TitleType = searchItem.MediaType == "tv" 
                    ? "TV Series" 
                    : (searchItem.MediaType == "movie" && searchItem.GenreIds?.Contains(10770) == true ? "TV Movie" : "Movie")
            };
            
            SelectedItem = tempItem;
            SelectedMovie = new TmdbMovie 
            { 
                Title = tempItem.Title, 
                OriginalTitle = tempItem.OriginalTitle,
                ReleaseDate = tempItem.Year,
                PosterPath = searchItem.PosterPath
            };

            IsModalOpen = false;
            IsSidePanelOpen = true; // Always open SidePanel

            IsLoadingDetails = true;
            NotifyStateChanged(fullRefresh: false);

            try { _lastIsMobile = await _js.InvokeAsync<bool>("uiHelpers.isMobile"); } catch { }

            var details = await GetTmdbDetailsByIdAsync(searchItem.Id, searchItem.MediaType);
            if (details != null && SelectedItem == tempItem)
            {
                SelectedMovie = details;
                SelectedItem.ImdbId = details.ImdbId ?? "";
                IsLoadingDetails = false;
                NotifyStateChanged(fullRefresh: false);
            }
        }
        finally
        {
            _showDetailsInProgress = false;
        }
    }

    public async Task ShowRandomMovieAsync()
    {
        var pool = FilteredItems.Any() ? FilteredItems.ToList() : Items.Where(i => i.Status == WatchlistStatus.Pending).ToList();
        if (pool.Any())
        {
            var random = pool[Random.Shared.Next(pool.Count)];
            await ShowDetailsAsync(random);
        }
        else
        {
            _ = ShowToastAsync("Your library is currently empty! Please add some movies to your watchlist first.", 3500);
        }
    }

    public async Task ShowRandomFromFilteredAsync(WatchlistStatus currentStatus)
    {
        var pool = (currentStatus == WatchlistStatus.Watched ? WatchedItems : FilteredItems).ToList();
        if (pool.Any())
        {
            var random = pool[Random.Shared.Next(pool.Count)];
            await ShowDetailsAsync(random);
        }
        else
        {
            _ = ShowToastAsync("No matches found for your current filters!");
        }
    }

    public async Task ShowGlobalRandomMovieAsync()
    {
        var apiKey = TmdbApiKey;
        try
        {
            // Pick a random page from the top 500 pages of popular movies
            int randomPage = Random.Shared.Next(1, 501);
            var url = $"https://api.themoviedb.org/3/discover/movie?api_key={apiKey}&sort_by=popularity.desc&page={randomPage}&vote_count.gte=100&include_adult=false";
            
            var response = await _http.GetFromJsonAsync<TmdbSearchResponse>(url);
            if (response?.Results != null && response.Results.Any())
            {
                // Filter out items already in the user's library
                var results = response.Results.Where(r => 
                    !Items.Any(i => i.Title.Equals(r.Title, StringComparison.OrdinalIgnoreCase))
                ).ToList();

                if (!results.Any()) results = response.Results; // Fallback if all are in library

                var chosen = results[Random.Shared.Next(results.Count)];
                chosen.MediaType = "movie"; // discover/movie only returns movies
                await ShowDetailsAsync(chosen);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Global random movie fetch failed");
            _ = ShowToastAsync("Failed to fetch a random movie. Check your connection.");
        }
    }

    public void CloseModal()
    {
        IsModalOpen = false;
        IsSidePanelOpen = false; // Also close side panel if it was open
        SelectedItem = null;
        SelectedMovie = null;
        NotifyStateChanged(fullRefresh: false);
    }

    public void CloseSidePanel()
    {
        IsSidePanelOpen = false;
        SelectedItem = null;
        SelectedMovie = null;
        NotifyStateChanged(fullRefresh: false);
    }

    public async Task OpenFranchisePageAsync(TmdbCollection collection)
    {
        IsFranchisePageOpen = true;
        SelectedCollection = collection;
        NotifyStateChanged(fullRefresh: false);
    }

    public void CloseFranchisePage()
    {
        IsFranchisePageOpen = false;
        SelectedCollection = null;
        NotifyStateChanged(fullRefresh: false);
    }

    public async Task OpenPersonProfileAsync(int personId)
    {
        _nav.NavigateTo($"person/{personId}");
    }

    public void ClosePersonProfile()
    {
        IsPersonProfileOpen = false;
        SelectedPerson = null;
        SelectedPersonCredits = null;
        NotifyStateChanged(fullRefresh: false);
    }

    private async Task<TmdbPerson?> GetPersonDetailsAsync(int personId)
    {
        if (_personCache.TryGetValue(personId, out var cached)) return cached;

        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/person/{personId}?api_key={apiKey}";
        try
        {
            var person = await _http.GetFromJsonAsync<TmdbPerson>(url);
            if (person != null)
            {
                _personCache[personId] = person;
                return person;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "TMDB person {PersonId} details fetch failed", personId); }
        return null;
    }

    private async Task<TmdbPersonCombinedCredits?> GetPersonCreditsAsync(int personId)
    {
        if (_personCreditsCache.TryGetValue(personId, out var cached)) return cached;

        var apiKey = TmdbApiKey;
        var url = $"https://api.themoviedb.org/3/person/{personId}/combined_credits?api_key={apiKey}";
        try
        {
            var credits = await _http.GetFromJsonAsync<TmdbPersonCombinedCredits>(url);
            if (credits != null)
            {
                // Sort by popularity and filter out very obscure titles if needed
                credits.Cast = credits.Cast.OrderByDescending(c => c.VoteAverage).ToList();
                credits.Crew = credits.Crew.OrderByDescending(c => c.VoteAverage).ToList();
                _personCreditsCache[personId] = credits;
                return credits;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "TMDB person {PersonId} credits fetch failed", personId); }
        return null;
    }

    public async Task<WikipediaSnippet?> GetWikipediaSnippetAsync(string title, int? year = null, string? mediaType = "movie")
    {
        try
        {
            var suffixes = mediaType == "tv" 
                ? new[] { "TV series", "TV show", "series" } 
                : new[] { "film", "movie" };

            var attemptsList = new List<string>();
            if (year.HasValue)
            {
                foreach (var s in suffixes) attemptsList.Add($"{title} ({year} {s})");
                foreach (var s in suffixes) attemptsList.Add($"{title} ({s})");
            }
            else
            {
                foreach (var s in suffixes) attemptsList.Add($"{title} ({s})");
            }
            attemptsList.Add(title);

            string[] searchAttempts = attemptsList.ToArray();

            foreach (var query in searchAttempts)
            {
                var escapedQuery = Uri.EscapeDataString(query);
                // First: Find the correct title and check for disambiguation
                var url = $"https://en.wikipedia.org/w/api.php?action=query&prop=extracts&exintro=1&explaintext=1&titles={escapedQuery}&format=json&origin=*&formatversion=2";
                var result = await _http.GetFromJsonAsync<WikipediaApiResponse>(url);
                
                var page = result?.Query?.Pages?.FirstOrDefault();
                if (page != null && !page.Missing && !string.IsNullOrWhiteSpace(page.Extract))
                {
                    var isDisambiguation = page.Extract.Contains("most commonly refers to:", StringComparison.OrdinalIgnoreCase) || 
                                          page.Extract.Contains("may refer to:", StringComparison.OrdinalIgnoreCase) ||
                                          (page.Title?.Contains("(disambiguation)", StringComparison.OrdinalIgnoreCase) ?? false);
                    
                    if (!isDisambiguation)
                    {
                        // Second: Get actual HTML content with links using action=parse
                        var actualTitle = page.Title ?? query;
                        var parseUrl = $"https://en.wikipedia.org/w/api.php?action=parse&page={Uri.EscapeDataString(actualTitle)}&prop=text&format=json&origin=*";
                        var parseResult = await _http.GetFromJsonAsync<WikipediaParseResponse>(parseUrl);
                        var html = parseResult?.Parse?.Text?.Value;

                        if (!string.IsNullOrWhiteSpace(html))
                        {
                            return new WikipediaSnippet { 
                                Title = actualTitle, 
                                Extract = html,
                                ContentUrls = new WikipediaUrls { 
                                    Desktop = new WikipediaDesktopUrls { 
                                        Page = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(actualTitle)}" 
                                    } 
                                }
                            };
                        }
                    }
                }
            }
            return null;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Wikipedia snippet fetch failed for '{Title}'", title); return null; }
    }

    public async Task CreateCollectionAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        Collections.Add(new CustomCollection { Name = name });
        await PersistAsync();
        NotifyStateChanged();
    }

    public async Task DeleteCollectionAsync(Guid id)
    {
        var col = Collections.FirstOrDefault(c => c.Id == id);
        if (col != null)
        {
            Collections.Remove(col);
            await PersistAsync();
            NotifyStateChanged();
        }
    }

    public async Task RenameCollectionAsync(Guid id, string newName)
    {
        var col = Collections.FirstOrDefault(c => c.Id == id);
        if (col != null && !string.IsNullOrWhiteSpace(newName))
        {
            col.Name = newName;
            await PersistAsync();
            NotifyStateChanged();
        }
    }

    public async Task AddMovieToCollectionAsync(Guid collectionId, string imdbId)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col != null && !col.Items.Any(i => i.ImdbId == imdbId))
        {
            var maxOrder = col.Items.Any() ? col.Items.Max(i => i.Order) : -1;
            col.Items.Add(new CollectionItem { ImdbId = imdbId, Order = maxOrder + 1 });
            
            // Set poster if not set
            if (string.IsNullOrEmpty(col.PosterPath))
            {
                var item = Items.FirstOrDefault(i => i.ImdbId == imdbId);
                if (item != null) col.PosterPath = item.PosterPath;
            }

            await PersistAsync();
            NotifyStateChanged();
        }
    }

    public async Task BulkAddMoviesToCollectionAsync(Guid collectionId, IEnumerable<string> imdbIds)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col != null)
        {
            bool added = false;
            var maxOrder = col.Items.Any() ? col.Items.Max(i => i.Order) : -1;
            
            foreach (var id in imdbIds)
            {
                if (!col.Items.Any(i => i.ImdbId == id))
                {
                    col.Items.Add(new CollectionItem { ImdbId = id, Order = ++maxOrder });
                    added = true;
                }
            }

            if (added)
            {
                if (string.IsNullOrEmpty(col.PosterPath) && col.Items.Any())
                {
                    var firstId = col.Items.OrderBy(i => i.Order).First().ImdbId;
                    var item = Items.FirstOrDefault(i => i.ImdbId == firstId);
                    if (item != null) col.PosterPath = item.PosterPath;
                }
                await PersistAsync();
                NotifyStateChanged();
            }
        }
    }

    public async Task RemoveMovieFromCollectionAsync(Guid collectionId, string imdbId)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col != null)
        {
            var itemToRemove = col.Items.FirstOrDefault(i => i.ImdbId == imdbId);
            if (itemToRemove != null)
            {
                col.Items.Remove(itemToRemove);
                
                // Update poster if it was the one removed
                var item = Items.FirstOrDefault(i => i.ImdbId == imdbId);
                if (item != null && col.PosterPath == item.PosterPath)
                {
                    if (col.Items.Any())
                    {
                        var nextId = col.Items.OrderBy(i => i.Order).First().ImdbId;
                        var nextItem = Items.FirstOrDefault(i => i.ImdbId == nextId);
                        col.PosterPath = nextItem?.PosterPath;
                    }
                    else
                    {
                        col.PosterPath = null;
                    }
                }

                await PersistAsync();
                NotifyStateChanged();
            }
        }
    }

    public async Task MoveCollectionItemUpAsync(Guid collectionId, string imdbId)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col == null) return;

        var sorted = col.Items.OrderBy(i => i.Order).ToList();
        var idx = sorted.FindIndex(i => i.ImdbId == imdbId);
        if (idx <= 0) return; // Already at top or not found

        // Swap order values with preceding item
        var current = sorted[idx];
        var prev = sorted[idx - 1];
        
        int temp = current.Order;
        current.Order = prev.Order;
        prev.Order = temp;

        await PersistAsync();
        NotifyStateChanged();
    }

    public async Task MoveCollectionItemDownAsync(Guid collectionId, string imdbId)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col == null) return;

        var sorted = col.Items.OrderBy(i => i.Order).ToList();
        var idx = sorted.FindIndex(i => i.ImdbId == imdbId);
        if (idx < 0 || idx >= sorted.Count - 1) return; // Already at bottom or not found

        // Swap order values with following item
        var current = sorted[idx];
        var next = sorted[idx + 1];
        
        int temp = current.Order;
        current.Order = next.Order;
        next.Order = temp;

        await PersistAsync();
        NotifyStateChanged();
    }

    public async Task SetCollectionItemRankAsync(Guid collectionId, string imdbId, int newRank)
    {
        var col = Collections.FirstOrDefault(c => c.Id == collectionId);
        if (col == null) return;

        var items = col.Items.OrderBy(i => i.Order).ToList();
        var itemToMove = items.FirstOrDefault(i => i.ImdbId == imdbId);
        if (itemToMove == null) return;

        int oldIdx = items.IndexOf(itemToMove);
        int newIdx = Math.Clamp(newRank - 1, 0, items.Count - 1);

        if (oldIdx == newIdx) return;

        items.RemoveAt(oldIdx);
        items.Insert(newIdx, itemToMove);

        // Re-assign orders
        for (int i = 0; i < items.Count; i++)
        {
            items[i].Order = i;
        }

        await PersistAsync();
        NotifyStateChanged();
    }
}



public class TmdbFindResult
{
    [JsonPropertyName("movie_results")]
    public List<TmdbMovie> MovieResults { get; set; } = new();
    [JsonPropertyName("tv_results")]
    public List<TmdbTvResult> TvResults { get; set; } = new();
}

public class TmdbSearchResult
{
    [JsonPropertyName("results")]
    public List<TmdbSearchItem> Results { get; set; } = new();
}

public class TmdbSearchItem
{
    public int Id { get; set; }
    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }
    public string? Name { get; set; }
    public string? Title { get; set; }
    [JsonPropertyName("first_air_date")]
    public string? FirstAirDate { get; set; }
    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }
}

public class TmdbExternalIds
{
    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }
}

public class WikipediaParseResponse
{
    [JsonPropertyName("parse")]
    public WikipediaParse? Parse { get; set; }
}

public class WikipediaParse
{
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("text")]
    public WikipediaText? Text { get; set; }
}

public class WikipediaText
{
    [JsonPropertyName("*")]
    public string? Value { get; set; }
}
