using System.Globalization;
using HomeTracker.App.Resources.Strings;
using HomeTracker.Platform.Core.Documents;
using HomeTracker.Platform.Core.Travelers;

using Visibility = HomeTracker.Platform.Core.Documents.Visibility;

using HomeTracker.App.Services;

namespace HomeTracker.App.Travel;

/// <summary>A document as one row in a list.</summary>
public sealed record DocumentRow(string Id, string Icon, string Title, string Subtitle, string When, string? Badge, Color? BadgeColor, bool IsPrivate);

/// <summary>Turns domain objects into the text people see. Status colours are always paired with words (accessibility).</summary>
public static class Display
{
    public static string Icon(DocumentType type) => type switch
    {
        DocumentType.Flight => "✈",
        DocumentType.BoardingPass => "🎫",
        DocumentType.Train => "🚆",
        DocumentType.Bus => "🚌",
        DocumentType.Hotel => "🏨",
        DocumentType.Event => "🎟",
        DocumentType.Visa => "🛂",
        DocumentType.Passport => "📘",
        _ => "📄",
    };

    public static string TypeName(DocumentType type) => type switch
    {
        DocumentType.Flight => TravelResources.Type_Flight,
        DocumentType.BoardingPass => TravelResources.Type_BoardingPass,
        DocumentType.Train => TravelResources.Type_Train,
        DocumentType.Bus => TravelResources.Type_Bus,
        DocumentType.Hotel => TravelResources.Type_Hotel,
        DocumentType.Event => TravelResources.Type_Event,
        DocumentType.Visa => TravelResources.Type_Visa,
        DocumentType.Passport => TravelResources.Type_Passport,
        _ => TravelResources.Type_Other,
    };

    public static string When(LocalDateTimeZ? time) =>
        time is { } t ? t.Local.ToString(t.HasTime ? "ddd d MMM yyyy, HH:mm" : "ddd d MMM yyyy", CultureInfo.CurrentCulture) : "";

    public static string Route(Segment s) => s.To is null ? s.From.Display : $"{s.From.Display} → {s.To.Display}";

    public static string Travelers(TravelDocument d, IReadOnlyDictionary<string, Traveler> travelers) =>
        string.Join(", ", d.AllTravelerIds().Select(id => travelers.TryGetValue(id, out var t) ? t.DisplayName : null).Where(n => n is not null));

    public static DocumentRow Row(TravelDocument d, IReadOnlyDictionary<string, Traveler> travelers, DateTimeOffset now)
    {
        var first = d.Segments.FirstOrDefault();
        var subtitle = string.Join(" · ", new[]
        {
            first?.ServiceNumber,
            d.Pnr is null ? null : "PNR " + d.Pnr,
            Travelers(d, travelers),
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

        string? badge = null;
        Color? color = null;
        if (d.Identity?.ExpiresOn is { } expires)
        {
            var days = expires.DayNumber - DateOnly.FromDateTime(now.LocalDateTime).DayNumber;
            (badge, color) = days < 0 ? (TravelResources.Badge_Expired, Danger) : days <= 90 ? (string.Format(TravelResources.Badge_ExpiresIn, days), Warning) : (null, null);
        }

        var when = d.Identity?.ExpiresOn is { } e
            ? string.Format(TravelResources.Document_ValidUntil, e.ToString("d MMM yyyy", CultureInfo.CurrentCulture))
            : When(first?.Departs);
        return new DocumentRow(d.Id, Icon(d.Type), d.Title, subtitle, when, badge, color, d.Visibility == Visibility.Private);
    }

    public static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? TravelResources.Time_JustNow
        : span.TotalHours < 1 ? string.Format(TravelResources.Time_MinutesAgo, (int)span.TotalMinutes)
        : span.TotalDays < 1 ? string.Format(TravelResources.Time_HoursAgo, (int)span.TotalHours)
        : string.Format(TravelResources.Time_DaysAgo, (int)span.TotalDays);

    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes / (1024.0 * 1024):0.0} MB",
    };

    public static Color Danger => (Color)Application.Current!.Resources["Danger"];

    public static Color Warning => (Color)Application.Current!.Resources["Warning"];

    public static Color Ok => (Color)Application.Current!.Resources["Ok"];
}
