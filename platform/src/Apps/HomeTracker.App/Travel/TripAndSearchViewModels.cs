using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HomeTracker.App.Resources.Strings;
using HomeTracker.Platform.Core.Documents;
using HomeTracker.Platform.Core.Trips;

using HomeTracker.App.Services;

namespace HomeTracker.App.Travel;

/// <param name="IsDocument">A single document that isn't part of any trip (opens the document instead of a trip).</param>
public sealed record TripRow(string Id, string Name, string Dates, string Details, bool IsDocument = false);

/// <summary>
/// Trips by status (FR-R3): Upcoming, Ongoing, Completed. Documents that aren't in a trip are listed too, as one-item
/// journeys (C-018): a single flight or hotel is still an upcoming or completed journey for the person looking.
/// </summary>
public sealed partial class TripsViewModel(VaultHost host, ImportCoordinator importer) : ObservableObject, ILoads
{
    [ObservableProperty]
    public partial TripStatus Status { get; set; } = TripStatus.Upcoming;

    [ObservableProperty]
    public partial string StatusText { get; set; } = TravelResources.Trips_Upcoming;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public ObservableCollection<TripRow> Trips { get; } = [];

    public async Task LoadAsync()
    {
        Trips.Clear();
        StatusText = Status switch
        {
            TripStatus.Upcoming => TravelResources.Trips_Upcoming,
            TripStatus.Ongoing => TravelResources.Trips_Ongoing,
            _ => TravelResources.Trips_Completed,
        };
        if (await importer.CurrentFamilyAsync() is not { } familyId)
        {
            IsEmpty = true;
            return;
        }

        var s = host.Services;
        var travelers = await s.Travelers.MapAsync(familyId);
        var now = s.Session.Now;
        var rows = new List<(DateTimeOffset? Start, TripRow Row)>();
        foreach (var trip in (await s.TripService.ByStatusAsync(familyId))[Status])
        {
            var names = string.Join(", ", trip.TravelerIds.Select(id => travelers.TryGetValue(id, out var t) ? t.DisplayName : null).Where(n => n is not null));
            var dates = trip.StartsUtc is { } a && trip.EndsUtc is { } b ? TripStatuses.DateRange(a.LocalDateTime, b.LocalDateTime) : "";
            rows.Add((trip.StartsUtc, new TripRow(trip.Trip.Id, trip.Trip.Name, dates, string.Format(TravelResources.Trips_Documents, trip.Documents.Count) + (names.Length > 0 ? " · " + names : ""))));
        }

        // Journeys that aren't in a trip: transport, stays and events with dates (boarding passes show with their ticket).
        var loose = (await s.Documents.ListAsync(familyId)).Where(d =>
            d.TripId is null
            && d.StartsUtc is not null
            && d.Type is not (DocumentType.Visa or DocumentType.Passport or DocumentType.Other)
            && (d.Type != DocumentType.BoardingPass || d.BoardingPass is null)
            && TripStatuses.Of(d.StartsUtc, d.EndsUtc, now) == Status);
        foreach (var doc in loose)
        {
            var row = Display.Row(doc, travelers, now);
            rows.Add((doc.StartsUtc, new TripRow(doc.Id, $"{row.Icon} {doc.Title}", row.When, row.Subtitle, IsDocument: true)));
        }

        var ordered = Status == TripStatus.Completed ? rows.OrderByDescending(r => r.Start) : rows.OrderBy(r => r.Start);
        foreach (var (_, row) in ordered)
        {
            Trips.Add(row);
        }

        IsEmpty = Trips.Count == 0;
    }

    [RelayCommand]
    private async Task ShowAsync(string status)
    {
        Status = Enum.Parse<TripStatus>(status);
        await LoadAsync();
    }

    [RelayCommand]
    private Task OpenAsync(TripRow row) => row.IsDocument ? Nav.DocumentAsync(row.Id) : Nav.GoAsync($"trip?id={row.Id}");
}

/// <summary>One journey (ticket) in a trip: "ONWARD · ✈ Raipur → Hyderabad · Mon 12 Dec, 06:10 → 08:05 · Seat 12A".</summary>
public sealed record TripLegRow(string Id, string Label, string Icon, string Route, string When, string Details);

/// <summary>
/// One trip (D65): its journeys in order (Onward / Return, or Journey 1, 2, 3…), each opening its ticket; add a ticket to
/// the trip, rename, delete the trip (documents stay in the vault).
/// </summary>
public sealed partial class TripViewModel(VaultHost host, Dialogs dialogs, ImportCoordinator importer) : ObservableObject, IQueryAttributable, ILoads
{
    public ObservableCollection<TripLegRow> Journeys { get; } = [];

    [RelayCommand]
    private Task OpenJourneyAsync(TripLegRow row) => Nav.DocumentAsync(row.Id);

    [RelayCommand]
    private async Task AddTicketAsync()
    {
        importer.PendingTripId = _id;
        await importer.AddAsync();
    }

    /// <summary>Labels for the trip's tickets in order: two transport tickets are Onward and Return, more are numbered.</summary>
    internal static IReadOnlyList<TripLegRow> Rows(IReadOnlyList<TravelDocument> documents, IReadOnlyDictionary<string, HomeTracker.Platform.Core.Travelers.Traveler> travelers)
    {
        var transport = documents.Where(d => d.Type is DocumentType.Flight or DocumentType.Train or DocumentType.Bus or DocumentType.Other or DocumentType.BoardingPass && d.Segments.Count > 0).ToList();
        var number = 0;
        var rows = new List<TripLegRow>();
        foreach (var doc in documents)
        {
            var first = doc.Segments.FirstOrDefault();
            var last = doc.Segments.LastOrDefault();
            string label;
            if (transport.Contains(doc))
            {
                number++;
                label = transport.Count == 2 ? (number == 1 ? TravelResources.Trip_Onward : TravelResources.Trip_Return) : string.Format(TravelResources.Trip_Journey, number);
            }
            else
            {
                label = Display.TypeName(doc.Type);
            }

            var route = first is null ? doc.Title
                : doc.Segments.Count == 1 ? Display.Route(first)
                : string.Join(" → ", doc.Segments.Select(s => s.From.Display).Append(last!.To?.Display ?? ""));
            var when = first?.Departs is { } dep
                ? Display.When(dep) + (last?.Arrives is { } arr ? " → " + (arr.Local.Date == dep.Local.Date ? arr.Local.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture) : Display.When(arr)) : "")
                : "";
            var details = string.Join(" · ", new[]
            {
                string.Join(", ", doc.Segments.Select(s => s.ServiceNumber).Where(n => n is not null)),
                first?.Seat is { } seat ? string.Format(TravelResources.Home_Seat, seat) : null,
                doc.Pnr is null ? null : "PNR " + doc.Pnr,
                Display.Travelers(doc, travelers),
            }.Where(x => !string.IsNullOrWhiteSpace(x)));
            rows.Add(new TripLegRow(doc.Id, label.ToUpperInvariant(), Display.Icon(doc.Type), route, when, details));
        }

        return rows;
    }

    private string _id = "";

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Dates { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    public void ApplyQueryAttributes(IDictionary<string, object> query) => _id = query["id"]?.ToString() ?? "";

    public async Task LoadAsync()
    {
        var s = host.Services;
        if (await s.Trips.GetAsync(_id) is not { IsDeleted: false } trip)
        {
            await Nav.BackAsync();
            return;
        }

        var view = (await s.TripService.ListAsync(trip.FamilyId)).First(v => v.Trip.Id == _id);
        var travelers = await s.Travelers.MapAsync(trip.FamilyId);
        Name = trip.Name;
        Dates = view.StartsUtc is { } a && view.EndsUtc is { } b ? TripStatuses.DateRange(a.LocalDateTime, b.LocalDateTime) : "";
        StatusText = view.Status(s.Session.Now) switch
        {
            TripStatus.Upcoming => TravelResources.Trips_Upcoming,
            TripStatus.Ongoing => TravelResources.Trips_Ongoing,
            _ => TravelResources.Trips_Completed,
        };
        Journeys.Clear();
        foreach (var row in Rows(view.Documents, travelers))
        {
            Journeys.Add(row);
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        var name = await dialogs.PromptAsync(TravelResources.Trip_NameTitle, TravelResources.Trip_NamePrompt, Name, maxLength: 60);
        if (!string.IsNullOrWhiteSpace(name))
        {
            await host.Services.TripService.RenameAsync(_id, name);
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (await dialogs.ConfirmAsync(TravelResources.Trip_DeleteTitle, TravelResources.Trip_DeleteText, TravelResources.Common_Delete))
        {
            await host.Services.TripService.DeleteAsync(_id);
            await Nav.BackAsync();
        }
    }
}

public sealed record FilterChip(string Label, DocumentType? Type, bool Selected);

/// <summary>
/// Global search (FR-S1): city (any name), airport/station code, passenger, provider, PNR, flight number, notes.
/// With an empty box it lists every document, filterable by type.
/// </summary>
public sealed partial class SearchViewModel(VaultHost host, ImportCoordinator importer) : ObservableObject, ILoads
{
    private CancellationTokenSource? _typing;
    private DocumentType? _type;

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    public ObservableCollection<DocumentRow> Results { get; } = [];

    public ObservableCollection<FilterChip> Filters { get; } = [];

    partial void OnQueryChanged(string value)
    {
        _typing?.Cancel();
        var cts = _typing = new CancellationTokenSource();
        _ = Task.Delay(250, cts.Token).ContinueWith(_ => MainThread.InvokeOnMainThreadAsync(LoadAsync), cts.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    public async Task LoadAsync()
    {
        BuildFilters();
        if (await importer.CurrentFamilyAsync() is not { } familyId)
        {
            Results.Clear();
            return;
        }

        var s = host.Services;
        var docs = string.IsNullOrWhiteSpace(Query)
            ? (await s.Documents.ListAsync(familyId)).OrderByDescending(d => d.StartsUtc ?? d.CreatedAt).ToList()
            : (await s.Search.SearchAsync(familyId, Query)).ToList();
        if (_type is { } type)
        {
            docs = docs.Where(d => d.Type == type || (type == DocumentType.Passport && d.Type == DocumentType.Visa)).ToList();
        }

        var travelers = await s.Travelers.MapAsync(familyId);
        Results.Clear();
        foreach (var doc in docs.Take(200))
        {
            Results.Add(Display.Row(doc, travelers, s.Session.Now));
        }

        Summary = string.Format(TravelResources.Search_Count, Results.Count);
    }

    private void BuildFilters()
    {
        Filters.Clear();
        Filters.Add(new FilterChip(TravelResources.Search_All, null, _type is null));
        foreach (var (label, type) in new[]
                 {
                     (TravelResources.Type_Flight, DocumentType.Flight), (TravelResources.Type_Train, DocumentType.Train), (TravelResources.Type_Bus, DocumentType.Bus),
                     (TravelResources.Type_Hotel, DocumentType.Hotel), (TravelResources.Type_Event, DocumentType.Event), (TravelResources.Search_Ids, DocumentType.Passport),
                     (TravelResources.Type_BoardingPass, DocumentType.BoardingPass),
                 })
        {
            Filters.Add(new FilterChip(label, type, _type == type));
        }
    }

    [RelayCommand]
    private async Task FilterAsync(FilterChip chip)
    {
        _type = chip.Type;
        await LoadAsync();
    }

    [RelayCommand]
    private Task OpenAsync(DocumentRow row) => Nav.DocumentAsync(row.Id);
}
