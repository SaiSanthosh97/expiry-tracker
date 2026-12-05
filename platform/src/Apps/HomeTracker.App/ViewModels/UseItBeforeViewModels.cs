using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HomeTracker.App.Resources.Strings;
using HomeTracker.App.Services;
using HomeTracker.App.Views;
using HomeTracker.Platform.Core.ExpiryEngine;
using HomeTracker.Platform.Core.Families;
using HomeTracker.Platform.Core.Items;
using HomeTracker.Platform.Core.LabelCapture;
using HomeTracker.Platform.Core.ShelfLife;
using HomeTracker.Platform.Device.HomeWidget;

namespace HomeTracker.App.ViewModels;

// The Use It Before tab and its screens, ported from Use It Before's app. Its "homes" are the app's groups, picked
// at the top like every tab (option B); food and medicine packs share the tab, with filter chips at the top.

public sealed record ItemCard(string Id, string Name, string Details, string StatusText, Color StatusColor, ImageSource? Photo)
{
    public bool HasPhoto => Photo is not null;
}

public sealed class ItemCardGroup(string title, Color color, IEnumerable<ItemCard> cards) : List<ItemCard>(cards)
{
    public string Title { get; } = title;

    public Color Color { get; } = color;
}

public sealed partial class FilterChip(string label, CategoryGroup? group) : ObservableObject
{
    public string Label { get; } = label;

    public CategoryGroup? Group { get; } = group;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

internal static class ItemCards
{
    public static async Task<ItemCard> ToCardAsync(VaultHost host, ItemEvaluation e, string? groupName = null)
    {
        var details = ItemText.Category(e.Item.CategoryId);
        if (groupName is not null)
        {
            details = groupName + " · " + details;
        }

        if (!string.IsNullOrEmpty(e.Item.AddedBy))
        {
            details += " · " + string.Format(AppResources.Item_By, e.Item.AddedBy);
        }

        if (e.Item.OpenedDate is not null)
        {
            details += " · " + AppResources.Status_Opened;
        }

        if (e.Item.Quantity > 1)
        {
            details += $" · ×{e.Item.Quantity}";
        }

        var photo = ItemText.Image(await host.Services.ItemPhotos.ReadAsync(e.Item));
        return new ItemCard(e.Item.Id, e.Item.Name, details, ItemText.Status(e), ItemText.StatusColor(e.Status.State), photo);
    }
}

/// <summary>The Use It Before tab: the open group's items by expiry (expired, use soon, fine, no date), Undo, Add.</summary>
public sealed partial class UseItBeforeViewModel : ObservableObject, ILoads
{
    private readonly VaultHost _host;
    private readonly AppSettings _settings;
    private readonly SyncScheduler _scheduler;
    private readonly Dialogs _dialogs;
    private readonly UndoService _undo;
    private readonly ItemSettings _itemSettings;
    private readonly ReminderHealth _health;
    private IReadOnlyList<Family> _groups = [];
    private CancellationTokenSource? _undoTimer;
    private string? _undoItemId;
    private bool _startupDone;

    public UseItBeforeViewModel(VaultHost host, AppSettings settings, SyncScheduler scheduler, Dialogs dialogs, UndoService undo, ItemSettings itemSettings, ReminderHealth health)
    {
        (_host, _settings, _scheduler, _dialogs, _undo, _itemSettings, _health) = (host, settings, scheduler, dialogs, undo, itemSettings, health);
        AllFilters =
        [
            new FilterChip(AppResources.Filter_All, null) { IsSelected = true },
            new FilterChip(AppResources.Filter_Food, CategoryGroup.Food),
            new FilterChip(AppResources.Filter_Medicines, CategoryGroup.Medicine),
            new FilterChip(AppResources.Filter_Other, CategoryGroup.Other),
        ];
    }

    private IReadOnlyList<FilterChip> AllFilters { get; }

    /// <summary>The chips for the sections this group uses ("All" only when it uses both).</summary>
    public ObservableCollection<FilterChip> Filters { get; } = [];

    [ObservableProperty]
    public partial bool HasGroup { get; set; }

    [ObservableProperty]
    public partial string GroupName { get; set; } = "Use It Before";

    [ObservableProperty]
    public partial bool CanSwitch { get; set; }

    [ObservableProperty]
    public partial bool SectionOff { get; set; }

    [ObservableProperty]
    public partial string SectionOffText { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowItems { get; set; }

    [ObservableProperty]
    public partial bool ShowFilters { get; set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    public ObservableCollection<ItemCardGroup> Groups { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUndo))]
    public partial string? UndoMessage { get; set; }

    public bool HasUndo => UndoMessage is not null;

    public async Task LoadAsync()
    {
        var s = _host.Services;
        _groups = (await s.Families.ListAsync()).ToList();
        var current = _groups.FirstOrDefault(g => g.Id == _settings.CurrentGroupId) ?? _groups.FirstOrDefault();
        _settings.CurrentGroupId = current?.Id;
        HasGroup = current is not null;
        CanSwitch = _groups.Count > 1;
        Groups.Clear();
        if (current is null)
        {
            ShowItems = false;
            return;
        }

        GroupName = current.Name;
        var usesFood = current.Uses(GroupSections.Food);
        var usesMedicines = current.Uses(GroupSections.Medicines);
        SectionOff = !usesFood && !usesMedicines;
        SectionOffText = $"{current.Name} doesn't use Use It Before. "
            + (current.IsAdmin(s.Session.MemberIdIn(current.Id)) ? "You can turn on Food or Medicines in More → Groups." : "An admin of the group can turn it on.");
        ShowItems = !SectionOff;

        // Only the chips for the sections this group uses; keep the chosen one if it's still there.
        var chosen = Filters.FirstOrDefault(f => f.IsSelected)?.Group;
        var visible = AllFilters.Where(f => f.Group switch
        {
            null => usesFood && usesMedicines,
            CategoryGroup.Medicine => usesMedicines,
            _ => usesFood,
        }).ToList();
        Filters.Clear();
        foreach (var chip in visible)
        {
            chip.IsSelected = false;
            Filters.Add(chip);
        }

        (visible.FirstOrDefault(f => f.Group == chosen) ?? visible.FirstOrDefault())?.IsSelected = true;
        ShowFilters = visible.Count > 1;

        var group = Filters.FirstOrDefault(f => f.IsSelected)?.Group;
        var open = (await s.Items.OpenAsync(current.Id)).Where(e => current.Uses(ItemSections.Of(e.Category)));
        var sections = ItemLists.ForHome(open, group);
        await AddGroupAsync(AppResources.Section_Expired, Palette.Expired, sections.Expired);
        await AddGroupAsync(AppResources.Section_UseSoon, Palette.UseSoon, sections.UseSoon);
        await AddGroupAsync(AppResources.Section_Fresh, Palette.Fresh, sections.Fresh);
        await AddGroupAsync(AppResources.Section_NoDate, Palette.NoDate, sections.NoDate);

        ShowPendingUndo();
        if (!_startupDone)
        {
            _startupDone = true;
            await StartRemindersAsync();
        }

        await ItemNavigation.GoAsync();
    }

    private async Task AddGroupAsync(string title, Color color, IReadOnlyList<ItemEvaluation> evaluations)
    {
        if (evaluations.Count > 0)
        {
            var cards = new List<ItemCard>();
            foreach (var e in evaluations)
            {
                cards.Add(await ItemCards.ToCardAsync(_host, e));
            }

            Groups.Add(new ItemCardGroup(title, color, cards));
        }
    }

    /// <summary>The first time the tab opens: ask for notifications once, set the daily reminder, tidy up photos.</summary>
    private async Task StartRemindersAsync()
    {
        if (!_itemSettings.NotificationsAsked)
        {
            _itemSettings.NotificationsAsked = true;
            await _dialogs.AlertAsync(AppResources.Welcome_Title, AppResources.About_Disclaimer);
            if (!await _health.RequestNotificationsAsync())
            {
                await _dialogs.AlertAsync(AppResources.Settings_Notifications, AppResources.Notifications_Denied);
            }
        }

        await _health.ScheduleAndCatchUpAsync();
        HomeWidget.Refresh();
        ScanService.ClearPickerCopies();
        foreach (var g in _groups)
        {
            await _host.Services.ItemPhotos.CleanUpAsync(g.Id, UndoService.WidgetWindow);
        }
    }

    private void ShowPendingUndo()
    {
        if (_undo.Take() is not { } pending || (HasUndo && pending.ItemId == _undoItemId))
        {
            return;
        }

        _undoItemId = pending.ItemId;
        UndoMessage = pending.Message;
        _undoTimer?.Cancel();
        var cts = _undoTimer = new CancellationTokenSource();
        _ = Task.Delay(UndoService.Window, cts.Token).ContinueWith(
            _ => MainThread.BeginInvokeOnMainThread(HideUndo), cts.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    // Only hides the bar: an action from the widget stays undoable for a few minutes (UndoService expires it).
    private void HideUndo()
    {
        UndoMessage = null;
        _undoItemId = null;
    }

    [RelayCommand]
    private async Task UndoAsync()
    {
        if (_undoItemId is { } id)
        {
            _undoTimer?.Cancel();
            HideUndo();
            _undo.Clear();
            await _host.Services.Items.ReopenAsync(id);
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task SelectFilterAsync(FilterChip chip)
    {
        foreach (var filter in Filters)
        {
            filter.IsSelected = filter == chip;
        }

        await LoadAsync();
    }

    [RelayCommand]
    private async Task SwitchGroupAsync()
    {
        var choice = await _dialogs.ChooseAsync("Switch group", _groups.Select(g => g.Name).ToArray());
        if (_groups.FirstOrDefault(g => g.Name == choice) is { } group)
        {
            _settings.CurrentGroupId = group.Id;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            await _scheduler.SyncNowAsync();
            await LoadAsync();
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private Task AddAsync() => Nav.GoAsync("uib-add");

    [RelayCommand]
    private Task OpenAsync(ItemCard card) => Nav.GoAsync($"uib-item?id={Uri.EscapeDataString(card.Id)}");

    [RelayCommand]
    private Task StartGroupAsync() => Nav.HomeAsync();

    [RelayCommand]
    private Task OpenReminderSettingsAsync() => Nav.GoAsync("reminders");
}

public sealed record DetailRow(string Label, string Value);

/// <summary>One item: status, photo, dates, and Used up / Thrown away / Opened today / Edit / Delete.</summary>
public sealed partial class TrackedItemViewModel(VaultHost host, UndoService undo, Dialogs dialogs) : ObservableObject, IQueryAttributable, ILoads
{
    private static readonly ShelfLifeDuration[] OpeningChoices =
    [
        ShelfLifeDuration.Days(2), ShelfLifeDuration.Weeks(1), ShelfLifeDuration.Weeks(2), ShelfLifeDuration.Months(1), ShelfLifeDuration.Months(3),
    ];

    private ItemEvaluation? _evaluation;
    private string? _id;
    private byte[]? _photo;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Category { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial Color StatusColor { get; set; } = Palette.NoDate;

    [ObservableProperty]
    public partial string LastDayText { get; set; } = "";

    [ObservableProperty]
    public partial bool CanMarkOpened { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhoto))]
    public partial ImageSource? Photo { get; set; }

    public bool HasPhoto => Photo is not null;

    /// <summary>Set when the item has a photo on another phone that hasn't arrived here yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhotoComing))]
    public partial string? PhotoComing { get; set; }

    public bool HasPhotoComing => PhotoComing is not null;

    public ObservableCollection<DetailRow> Details { get; } = [];

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var id) && id is string itemId)
        {
            _id = itemId;
        }
    }

    public async Task LoadAsync()
    {
        if (_id is null || await host.Services.Items.GetAsync(_id) is not { } evaluation)
        {
            return;
        }

        _evaluation = evaluation;
        var item = evaluation.Item;
        Name = item.Name;
        _photo = await host.Services.ItemPhotos.ReadAsync(item);
        Photo = ItemText.Image(_photo);
        PhotoComing = item.PhotoId is not null && _photo is null
            ? string.IsNullOrEmpty(item.AddedBy) ? AppResources.Item_PhotoComing : string.Format(AppResources.Item_PhotoComingFrom, item.AddedBy)
            : null;
        Category = ItemText.Category(item.CategoryId);
        StatusText = ItemText.Status(evaluation);
        StatusColor = ItemText.StatusColor(evaluation.Status.State);
        LastDayText = evaluation.Expiry.LastUsableDay is { } last ? string.Format(AppResources.Item_LastDay, ItemText.Date(last)) : "";
        // Loose items (sweets, leftovers) are counted from the day they were added; "opened" means nothing for them.
        CanMarkOpened = item.OpenedDate is null && item.ShelfLifeFromAdded is null;

        Details.Clear();
        Details.Add(new DetailRow(AppResources.Item_Added, ItemText.Date(item.AddedDate)
            + (string.IsNullOrEmpty(item.AddedBy) ? "" : " · " + string.Format(AppResources.Item_By, item.AddedBy))));
        if (item.PrintedExpiry is { } printed)
        {
            Details.Add(new DetailRow(AppResources.Item_PackExpiry, ItemText.Date(printed)));
        }

        if (item.ManufactureDate is { } made)
        {
            var goodFor = item.BestBeforeFromManufacture is { } bb ? $" + {ItemText.Duration(bb)}" : "";
            Details.Add(new DetailRow(AppResources.Item_MadeOn, ItemText.Date(made) + goodFor));
        }

        if (item.OpenedDate is { } opened)
        {
            var rule = item.AfterOpening ?? evaluation.Category?.AfterOpening;
            Details.Add(new DetailRow(AppResources.Item_Opened, ItemText.Date(opened) + (rule is { } r ? $" + {ItemText.Duration(r)}" : "")));
        }

        if (item.Quantity > 1)
        {
            Details.Add(new DetailRow(AppResources.Item_Quantity, item.Quantity.ToString(CultureInfo.CurrentCulture)));
        }
    }

    [RelayCommand]
    private async Task MarkOpenedAsync()
    {
        if (_evaluation is null)
        {
            return;
        }

        ShelfLifeDuration? choice = null;
        if (_evaluation.Category?.AfterOpening is null)
        {
            var labels = OpeningChoices.Select(ItemText.Duration).Append(AppResources.Opened_KeepPackDate).ToArray();
            var picked = await dialogs.ChooseAsync(AppResources.Opened_AskTitle, labels);
            if (picked is null)
            {
                return;
            }

            var index = Array.IndexOf(labels, picked);
            choice = index < OpeningChoices.Length ? OpeningChoices[index] : null;
        }

        await host.Services.Items.MarkOpenedAsync(_evaluation.Item.Id, choice);
        await LoadAsync();
    }

    /// <summary>Opens the photo full screen in the phone's photo viewer (a temporary copy, deleted on the next start).</summary>
    [RelayCommand]
    private async Task ViewPhotoAsync()
    {
        if (_photo is null)
        {
            return;
        }

        var path = Path.Combine(FileSystem.CacheDirectory, "view-photo.jpg");
        await File.WriteAllBytesAsync(path, _photo);
        await Launcher.Default.OpenAsync(new OpenFileRequest(Name, new ReadOnlyFile(path, "image/jpeg")));
    }

    [RelayCommand]
    private Task UsedUpAsync() => CloseAsync(ClosedReason.UsedUp, AppResources.Undo_UsedUp);

    [RelayCommand]
    private Task ThrownAsync() => CloseAsync(ClosedReason.ThrownAway, AppResources.Undo_Thrown);

    private async Task CloseAsync(ClosedReason reason, string undoFormat)
    {
        if (_evaluation is null)
        {
            return;
        }

        await host.Services.Items.CloseAsync(_evaluation.Item.Id, reason);
        undo.Offer(_evaluation.Item.Id, string.Format(undoFormat, _evaluation.Item.Name));
        await Nav.BackAsync();
    }

    [RelayCommand]
    private Task EditAsync() =>
        _evaluation is null ? Task.CompletedTask : Nav.GoAsync($"uib-add?id={Uri.EscapeDataString(_evaluation.Item.Id)}");

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_evaluation is null)
        {
            return;
        }

        if (await dialogs.ConfirmAsync(string.Format(AppResources.Item_DeleteTitle, _evaluation.Item.Name), AppResources.Item_DeleteText, AppResources.Common_Delete))
        {
            await host.Services.Items.DeleteAsync(_evaluation.Item.Id);
            await Nav.BackAsync();
        }
    }
}

public sealed partial class CategoryChip(ShelfLifeCategory category) : ObservableObject
{
    public ShelfLifeCategory Category { get; } = category;

    public string Label { get; } = ItemText.Category(category.Id);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>One row of the two-column category grid; each cell is a 0–1 list so both share one chip template.</summary>
public sealed record CategoryRow(CategoryChip Left, CategoryChip? Right)
{
    public IReadOnlyList<CategoryChip> LeftCell { get; } = [Left];

    public IReadOnlyList<CategoryChip> RightCell { get; } = Right is null ? [] : [Right];
}

/// <summary>
/// Add and edit (from Use It Before): one scrolling form with defaults, so most items need a few taps. A photo of the
/// pack is kept with the item and read for its barcode, name and dates. The item goes into the open group.
/// </summary>
public sealed partial class AddTrackedViewModel : ObservableObject, IQueryAttributable
{
    private const int YearsBack = 2;
    private const int YearsAhead = 10;

    private readonly VaultHost _host;
    private readonly AppSettings _settings;
    private readonly Dialogs _dialogs;
    private readonly ScanService _scan;
    private TrackedItem? _editing;
    private bool _loading;
    private string? _barcode;
    private ShelfLifeDuration? _afterOpeningFromLabel;

    /// <summary>A new photo taken on this screen (kept when saved), or the item's own photo.</summary>
    private byte[]? _photo;
    private bool _photoChanged;

    public AddTrackedViewModel(VaultHost host, AppSettings settings, Dialogs dialogs, ScanService scan)
    {
        (_host, _settings, _dialogs, _scan) = (host, settings, dialogs, scan);
        var catalog = host.Services.Catalog;
        Categories = new ObservableCollection<CategoryChip>(DefaultPresets.All.Select(p => catalog.Find(p.Id) ?? p).Select(c => new CategoryChip(c)));
        CategoryRows = Categories.Chunk(2).Select(pair => new CategoryRow(pair[0], pair.Length > 1 ? pair[1] : null)).ToList();
        Months = CultureInfo.CurrentCulture.DateTimeFormat.MonthNames.Take(12).ToList();
        var thisYear = host.Services.Items.Today.Year;
        Years = Enumerable.Range(thisYear - YearsBack, YearsBack + YearsAhead + 1).ToList();
        Days = Enumerable.Range(1, 31).ToList();
        Title = AppResources.Add_Title;
        ResetDates();
        SelectCategory(Categories.First(c => c.Category.Id == DefaultPresets.PackagedFood.Id), applyDefaults: true);
    }

    public ObservableCollection<CategoryChip> Categories { get; }

    public IReadOnlyList<CategoryRow> CategoryRows { get; }

    public IReadOnlyList<string> Months { get; }

    public IReadOnlyList<int> Years { get; }

    public IReadOnlyList<int> Days { get; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScanNote))]
    public partial string? ScanNote { get; set; }

    public bool HasScanNote => !string.IsNullOrEmpty(ScanNote);

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhoto))]
    public partial ImageSource? Photo { get; set; }

    public bool HasPhoto => Photo is not null;

    [ObservableProperty]
    public partial bool IsPackMode { get; set; }

    [ObservableProperty]
    public partial bool IsNoDateMode { get; set; }

    [ObservableProperty]
    public partial bool IsMadeMode { get; set; }

    [ObservableProperty]
    public partial bool HasDay { get; set; }

    [ObservableProperty]
    public partial int DayIndex { get; set; }

    [ObservableProperty]
    public partial int MonthIndex { get; set; }

    [ObservableProperty]
    public partial int YearIndex { get; set; }

    [ObservableProperty]
    public partial int ShelfDays { get; set; } = 3;

    [ObservableProperty]
    public partial int MadeMonthIndex { get; set; }

    [ObservableProperty]
    public partial int MadeYearIndex { get; set; }

    [ObservableProperty]
    public partial int GoodForMonths { get; set; } = 12;

    [ObservableProperty]
    public partial int Quantity { get; set; } = 1;

    [ObservableProperty]
    public partial string Preview { get; set; } = "";

    public string ShelfDaysText => ItemText.Duration(ShelfLifeDuration.Days(ShelfDays));

    public string GoodForMonthsText => ItemText.Duration(ShelfLifeDuration.Months(GoodForMonths));

    private CategoryChip SelectedCategory => Categories.FirstOrDefault(c => c.IsSelected) ?? Categories[0];

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var id) && id is string itemId)
        {
            _ = LoadForEditAsync(itemId);
        }
    }

    private async Task LoadForEditAsync(string id)
    {
        if (await _host.Services.Items.GetAsync(id) is not { } evaluation)
        {
            return;
        }

        _loading = true;
        var item = evaluation.Item;
        _editing = item;
        _barcode = item.Barcode;
        _photo = await _host.Services.ItemPhotos.ReadAsync(item);
        Photo = ItemText.Image(_photo);
        Title = AppResources.Edit_Title;
        Name = item.Name;
        Quantity = item.Quantity;
        if (Categories.FirstOrDefault(c => c.Category.Id == item.CategoryId) is { } chip)
        {
            SelectCategory(chip, applyDefaults: false);
        }

        if (item.PrintedExpiry is { } printed)
        {
            SetPackDate(printed, hasDay: printed.Day != DateTime.DaysInMonth(printed.Year, printed.Month));
        }
        else if (item is { ManufactureDate: { } made, BestBeforeFromManufacture: { Unit: ShelfLifeUnit.Months } bestBefore })
        {
            SetMadeDate(made, bestBefore.Amount);
        }
        else if (item.ShelfLifeFromAdded is { } shelfLife)
        {
            SetMode(noDate: true);
            ShelfDays = shelfLife.ApproximateDays;
        }

        _loading = false;
        UpdatePreview();
    }

    // Dates start empty on purpose: a pre-filled guess that is forgotten could record an item as good for far too long.
    private void ResetDates()
    {
        DayIndex = MonthIndex = YearIndex = MadeMonthIndex = MadeYearIndex = -1;
    }

    private void SetPackDate(DateOnly date, bool hasDay)
    {
        SetMode(pack: true);
        HasDay = hasDay;
        DayIndex = date.Day - 1;
        MonthIndex = date.Month - 1;
        YearIndex = IndexOfYear(date.Year);
    }

    private void SetMadeDate(DateOnly made, int goodForMonths)
    {
        SetMode(made: true);
        MadeMonthIndex = made.Month - 1;
        MadeYearIndex = IndexOfYear(made.Year);
        GoodForMonths = goodForMonths;
    }

    private int IndexOfYear(int year)
    {
        for (var i = 0; i < Years.Count; i++)
        {
            if (Years[i] == year)
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsDateMissing =>
        (IsPackMode && (MonthIndex < 0 || YearIndex < 0 || (HasDay && DayIndex < 0)))
        || (IsMadeMode && (MadeMonthIndex < 0 || MadeYearIndex < 0));

    private void SetMode(bool pack = false, bool noDate = false, bool made = false)
    {
        IsPackMode = pack;
        IsNoDateMode = noDate;
        IsMadeMode = made;
    }

    [RelayCommand]
    private void SelectCategory(CategoryChip chip) => SelectCategory(chip, applyDefaults: _editing is null);

    private void SelectCategory(CategoryChip chip, bool applyDefaults)
    {
        foreach (var c in Categories)
        {
            c.IsSelected = c == chip;
        }

        if (applyDefaults)
        {
            if (chip.Category.ShelfLife is { } shelfLife)
            {
                SetMode(noDate: true);
                ShelfDays = shelfLife.ApproximateDays;
            }
            else
            {
                SetMode(pack: true);
            }
        }

        UpdatePreview();
    }

    [RelayCommand]
    private void ChangeShelfDays(string delta) => ShelfDays = Math.Clamp(ShelfDays + int.Parse(delta, CultureInfo.InvariantCulture), 1, 365);

    [RelayCommand]
    private void ChangeGoodForMonths(string delta) => GoodForMonths = Math.Clamp(GoodForMonths + int.Parse(delta, CultureInfo.InvariantCulture), 1, 120);

    [RelayCommand]
    private void ChangeQuantity(string delta) => Quantity = Math.Clamp(Quantity + int.Parse(delta, CultureInfo.InvariantCulture), 1, 999);

    partial void OnIsPackModeChanged(bool value) => UpdatePreview();

    partial void OnIsNoDateModeChanged(bool value) => UpdatePreview();

    partial void OnIsMadeModeChanged(bool value) => UpdatePreview();

    partial void OnHasDayChanged(bool value) => UpdatePreview();

    partial void OnDayIndexChanged(int value) => UpdatePreview();

    partial void OnMonthIndexChanged(int value) => UpdatePreview();

    partial void OnYearIndexChanged(int value) => UpdatePreview();

    partial void OnMadeMonthIndexChanged(int value) => UpdatePreview();

    partial void OnMadeYearIndexChanged(int value) => UpdatePreview();

    partial void OnShelfDaysChanged(int value)
    {
        OnPropertyChanged(nameof(ShelfDaysText));
        UpdatePreview();
    }

    partial void OnGoodForMonthsChanged(int value)
    {
        OnPropertyChanged(nameof(GoodForMonthsText));
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_loading || Years is null)
        {
            return;
        }

        var evaluation = _host.Services.Items.Preview(BuildItem(_settings.CurrentGroupId ?? ""));
        Preview = evaluation.Expiry.LastUsableDay is { } last ? string.Format(AppResources.Add_LastDayPreview, ItemText.Date(last)) : "";
    }

    private TrackedItem BuildItem(string groupId)
    {
        var category = SelectedCategory.Category;
        var name = string.IsNullOrWhiteSpace(Name) ? SelectedCategory.Label : Name.Trim();
        var item = (_editing ?? new TrackedItem
        {
            Id = TrackedItem.NewId(),
            FamilyId = groupId,
            Name = name,
            CategoryId = category.Id,
            AddedDate = _host.Services.Items.Today,
        }) with
        {
            Name = name,
            CategoryId = category.Id,
            Quantity = Quantity,
            Barcode = _barcode,
            AfterOpening = _afterOpeningFromLabel ?? _editing?.AfterOpening,
            PrintedExpiry = null,
            ManufactureDate = null,
            BestBeforeFromManufacture = null,
            ShelfLifeFromAdded = null,
        };

        if (IsPackMode && TryGetYear(YearIndex, out var year) && MonthIndex >= 0 && !(HasDay && DayIndex < 0))
        {
            var month = MonthIndex + 1;
            var day = HasDay ? Math.Min(DayIndex + 1, DateTime.DaysInMonth(year, month)) : DateTime.DaysInMonth(year, month);
            return item with { PrintedExpiry = new DateOnly(year, month, day) };
        }

        if (IsMadeMode && TryGetYear(MadeYearIndex, out var madeYear) && MadeMonthIndex >= 0)
        {
            return item with
            {
                ManufactureDate = new DateOnly(madeYear, MadeMonthIndex + 1, 1),
                BestBeforeFromManufacture = ShelfLifeDuration.Months(GoodForMonths),
            };
        }

        return IsNoDateMode ? item with { ShelfLifeFromAdded = ShelfLifeDuration.Days(ShelfDays) } : item;
    }

    private bool TryGetYear(int index, out int year)
    {
        year = index >= 0 && index < Years.Count ? Years[index] : 0;
        return year > 0;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsDateMissing)
        {
            await _dialogs.AlertAsync(AppResources.Add_DateLabel, AppResources.Add_PickDate);
            return;
        }

        var groupId = _editing?.FamilyId ?? _settings.CurrentGroupId;
        if (groupId is null)
        {
            await _dialogs.AlertAsync(AppResources.Add_Title, "Start or join a group first (Lists tab).");
            return;
        }

        try
        {
            var item = BuildItem(groupId);
            if (_photoChanged)
            {
                // The old photo, if any, is removed by the next clean-up once nothing refers to it.
                item = _photo is { } jpeg
                    ? item with { PhotoId = await _host.Services.ItemPhotos.KeepAsync(groupId, jpeg), PhotoSize = jpeg.LongLength }
                    : item with { PhotoId = null, PhotoSize = 0 };
            }

            await _host.Services.Items.SaveAsync(item);
            await Nav.BackAsync();
        }
        catch (ItemRuleException ex)
        {
            await _dialogs.AlertAsync(Title, ex.Message);
        }
    }

    [RelayCommand]
    private void RemovePhoto() => SetPhoto(null);

    private void SetPhoto(byte[]? jpeg)
    {
        _photo = jpeg;
        _photoChanged = true;
        Photo = ItemText.Image(jpeg);
    }

    /// <summary>One photo of the product: kept so it's easy to recognise, and read for the barcode, name and dates.</summary>
    [RelayCommand]
    private async Task TakeProductPhotoAsync()
    {
        var photo = await _scan.GetPhotoAsync(AppResources.Scan_PhotoTitle);
        if (photo is null)
        {
            return;
        }

        PackReading? reading = null;
        try
        {
            IsBusy = true;
            if (await ScanService.ShrinkAsync(photo) is { } small)
            {
                SetPhoto(small);
            }

            reading = await _scan.ReadPackAsync(photo);
            await FillNameAsync(reading);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reading is a convenience; the photo and the form still work without it.
            Android.Util.Log.Warn("HomeTracker", $"Reading the photo failed: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            ScanService.Discard(photo);
        }

        if (reading is not null && await ApplyDatesAsync(reading.Dates, askWhenMissing: false))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            ScanNote = AppResources.Scan_NothingRead;
        }
    }

    private async Task FillNameAsync(PackReading reading)
    {
        if (reading.Barcode is { } code && (_editing?.FamilyId ?? _settings.CurrentGroupId) is { } groupId)
        {
            _barcode = code;
            var result = await _scan.LookupAsync(groupId, code);
            if (result.Product is { } product)
            {
                Name = product.Name;
                ScanNote = product.Source == HomeTracker.Platform.Core.ProductCatalog.ProductSource.OpenFoodFacts
                    ? AppResources.Scan_FromOpenFoodFacts
                    : AppResources.Scan_Remembered;
                if (product.CategoryId is { } categoryId && Categories.FirstOrDefault(c => c.Category.Id == categoryId) is { } chip)
                {
                    // Don't let the category's defaults overwrite a date already set or scanned.
                    SelectCategory(chip, applyDefaults: _editing is null && MonthIndex < 0 && MadeMonthIndex < 0);
                }

                return;
            }
        }

        // Never overwrite a name the person typed.
        if (string.IsNullOrWhiteSpace(Name) && reading.NameGuess is { } guess)
        {
            Name = guess;
            ScanNote = AppResources.Scan_NameFromLabel;
        }
    }

    [RelayCommand]
    private async Task ReadDateAsync()
    {
        var photo = await _scan.GetPhotoAsync(AppResources.Scan_DateTitle);
        if (photo is null)
        {
            return;
        }

        HomeTracker.Platform.Core.DateExtraction.LabelDateResult dates;
        try
        {
            IsBusy = true;
            dates = (await _scan.ReadDatesAsync(photo)).Dates;
        }
        finally
        {
            IsBusy = false;
            ScanService.Discard(photo);
        }

        await ApplyDatesAsync(dates, askWhenMissing: true);
    }

    /// <returns>True when a date was found and the person accepted it.</returns>
    private async Task<bool> ApplyDatesAsync(HomeTracker.Platform.Core.DateExtraction.LabelDateResult dates, bool askWhenMissing)
    {
        if (dates.ExpiryLastUsableDay is not { } last || IndexOfYear(last.Year) < 0)
        {
            if (askWhenMissing)
            {
                await _dialogs.AlertAsync(AppResources.Scan_DateTitle, AppResources.Scan_NoDate);
            }

            return false;
        }

        // Camera reading can be wrong: the person always confirms before the date is used.
        if (!await _dialogs.ConfirmAsync(
                askWhenMissing ? AppResources.Scan_DateTitle : AppResources.Scan_PhotoTitle,
                string.Format(AppResources.Scan_DateConfirm, ItemText.Date(last)),
                AppResources.Scan_Yes,
                AppResources.Scan_No))
        {
            return false;
        }

        _afterOpeningFromLabel = dates.AfterOpening;
        if (dates is { Expiry: null, Manufacture: { } made, BestBeforeFromManufacture: { Unit: ShelfLifeUnit.Months } bestBefore }
            && bestBefore.LastUsableDay(made.Date) == last)
        {
            SetMadeDate(made.Date, bestBefore.Amount);
        }
        else
        {
            SetPackDate(last, hasDay: dates.Expiry?.Precision == HomeTracker.Platform.Core.DateExtraction.DatePrecision.Day
                || last.Day != DateTime.DaysInMonth(last.Year, last.Month));
        }

        return true;
    }
}

/// <summary>"Needs your attention": today's reminder as a screen, with big buttons for each item and for snoozing.</summary>
public sealed partial class AttentionViewModel(VaultHost host, ReminderSource reminders) : ObservableObject, ILoads
{
    public ObservableCollection<ItemCard> Due { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AllDone))]
    public partial bool HasDue { get; set; }

    public bool AllDone => !HasDue;

    [ObservableProperty]
    public partial bool EveningAhead { get; set; }

    public async Task LoadAsync()
    {
        var due = await reminders.GetDueAsync();
        Due.Clear();
        foreach (var d in due)
        {
            Due.Add(await ItemCards.ToCardAsync(host, d.Item, d.Group));
        }

        HasDue = Due.Count > 0;
        EveningAhead = reminders.EveningAhead;
    }

    [RelayCommand]
    private Task UsedUpAsync(ItemCard card) => CloseItemAsync(card, ClosedReason.UsedUp);

    [RelayCommand]
    private Task ThrownAsync(ItemCard card) => CloseItemAsync(card, ClosedReason.ThrownAway);

    private async Task CloseItemAsync(ItemCard card, ClosedReason reason)
    {
        await host.Services.Items.CloseAsync(card.Id, reason);
        await LoadAsync();
        if (!HasDue)
        {
            await DoneAsync();
        }
    }

    [RelayCommand]
    private async Task SnoozeHourAsync()
    {
        ReminderSource.Snooze(DateTime.Now.AddHours(1));
        await LeaveAsync();
    }

    [RelayCommand]
    private async Task SnoozeEveningAsync()
    {
        reminders.SnoozeUntilEvening();
        await LeaveAsync();
    }

    [RelayCommand]
    private async Task TomorrowAsync()
    {
        await reminders.RemindTomorrowAsync();
        await LeaveAsync();
    }

    /// <summary>"Done": seen and dealt with, no evening repeat.</summary>
    [RelayCommand]
    private async Task DoneAsync()
    {
        reminders.MarkHandled();
        await LeaveAsync();
    }

    private static async Task LeaveAsync()
    {
        ItemNavigation.ReleaseLockScreen?.Invoke();
        if (Shell.Current.Navigation.NavigationStack.Count > 1)
        {
            await Nav.BackAsync();
        }
    }
}

/// <summary>Reminder settings for Use It Before (time, full screen, read aloud) and "Keep reminders working".</summary>
public sealed partial class ReminderSettingsViewModel(ItemSettings settings, ReminderHealth health, Dialogs dialogs) : ObservableObject, ILoads
{
    private bool _loading;

    [ObservableProperty]
    public partial TimeSpan ReminderTime { get; set; }

    [ObservableProperty]
    public partial bool NotificationsOk { get; set; }

    [ObservableProperty]
    public partial bool BatteryOk { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullScreenNeedsPermission))]
    public partial bool FullScreen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullScreenNeedsPermission))]
    public partial bool FullScreenAllowed { get; set; } = true;

    public bool FullScreenNeedsPermission => FullScreen && !FullScreenAllowed;

    [ObservableProperty]
    public partial bool ReadAloud { get; set; }

    public Task LoadAsync()
    {
        _loading = true;
        ReminderTime = settings.ReminderTime.ToTimeSpan();
        FullScreen = settings.FullScreenReminders;
        ReadAloud = settings.ReadAloud;
        NotificationsOk = health.NotificationsEnabled;
        BatteryOk = health.BatteryUnrestricted;
        FullScreenAllowed = HomeTracker.Platform.Device.Reminders.DailyReminders.CanShowFullScreen;
        _loading = false;
        return Task.CompletedTask;
    }

    partial void OnReminderTimeChanged(TimeSpan value)
    {
        if (!_loading)
        {
            settings.ReminderTime = TimeOnly.FromTimeSpan(value);
            HomeTracker.Platform.Device.Reminders.DailyReminders.Schedule();
        }
    }

    partial void OnFullScreenChanged(bool value)
    {
        if (!_loading)
        {
            settings.FullScreenReminders = value;
        }
    }

    partial void OnReadAloudChanged(bool value)
    {
        if (!_loading)
        {
            settings.ReadAloud = value;
        }
    }

    [RelayCommand]
    private async Task AllowNotificationsAsync()
    {
        if (!await health.RequestNotificationsAsync())
        {
            health.OpenAppSettings();
        }

        await LoadAsync();
    }

    [RelayCommand]
    private void FixBattery() => health.RequestBatteryUnrestricted();

    [RelayCommand]
    private void FixFullScreen()
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is { } activity)
        {
            HomeTracker.Platform.Device.Reminders.DailyReminders.OpenFullScreenSettings(activity);
        }
    }

    [RelayCommand]
    private void OpenAppSettings() => health.OpenAppSettings();

    [RelayCommand]
    private void SendTestReminder()
    {
        health.SendTestReminder();
        if (!health.NotificationsEnabled)
        {
            _ = dialogs.AlertAsync(AppResources.Settings_Notifications, AppResources.Notifications_Denied);
        }
    }
}
