using System.IO;
using System.Net;
using System.Net.Http;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using IcalCalendar = Ical.Net.Calendar;

namespace Widglass.Services;

/// <summary>One event on one calendar, in this PC's local time.</summary>
public sealed record CalendarEntry(string Title, DateTime Start, DateTime End, bool AllDay, string Location, string Color, string Calendar)
{
    /// <summary>True if the event takes up some of the day that starts at <paramref name="day"/>.</summary>
    public bool IsOn(DateTime day) => Start < day.AddDays(1) && (End > day || (End <= Start && Start >= day));
}

/// <summary>
/// Reads the imported calendars (Google and iCloud iCal links, or .ics files) and keeps them up to date.
/// The last good copy of each one is saved, so events still show when the PC is offline.
/// </summary>
public static class CalendarService
{
    /// <summary>How often the links are downloaded again.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(15);

    /// <summary>Colors given to new calendars, in order.</summary>
    public static readonly string[] Palette = ["#FF5FA8", "#4F7CFF", "#FFB13D", "#34C759", "#A86BFF", "#22C3D6", "#FF6B5F"];

    /// <summary>Raised on the UI thread when events or a calendar's status changed.</summary>
    public static event Action? Updated;

    private static readonly HttpClient Http = CreateClient();

    private static readonly string CacheFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Widglass", "calendars");

    private static readonly Dictionary<string, IcalCalendar> Loaded = [];
    private static readonly Dictionary<string, string> Problems = [];
    private static Task? _refreshing;
    private static DateTime _lastRefresh = DateTime.MinValue;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Widglass");
        return http;
    }

    /// <summary>True once the calendars were read at least once (from the web or from the saved copies).</summary>
    public static bool HasLoaded => _lastRefresh != DateTime.MinValue;

    /// <summary>How many events a calendar has, or null if it couldn't be read yet.</summary>
    public static int? EventCount(string id) => Loaded.TryGetValue(id, out var cal) ? cal.Events.Count : null;

    /// <summary>Why the last update of a calendar failed, or null if it worked.</summary>
    public static string? Problem(string id) => Problems.GetValueOrDefault(id);

    /// <summary>Downloads every calendar again if the last time was a while ago.</summary>
    public static Task RefreshIfDueAsync() =>
        DateTime.Now - _lastRefresh >= RefreshEvery ? RefreshAsync() : Task.CompletedTask;

    /// <summary>Downloads every calendar again. Calls made while one is running share it.</summary>
    public static Task RefreshAsync()
    {
        if (_refreshing is { IsCompleted: false }) return _refreshing;
        return _refreshing = RefreshAllAsync();
    }

    private static async Task RefreshAllAsync()
    {
        var feeds = Settings.Current.Calendars.ToList();
        await Task.WhenAll(feeds.Select(RefreshFeedAsync));

        // Forget calendars that were removed
        foreach (var id in Loaded.Keys.Except(feeds.Select(f => f.Id)).ToList())
            Loaded.Remove(id);
        _lastRefresh = DateTime.Now;
        Updated?.Invoke();
    }

    private static async Task RefreshFeedAsync(CalendarFeed feed)
    {
        try
        {
            var text = await DownloadAsync(feed.Source);
            Loaded[feed.Id] = await Task.Run(() => Parse(text));
            Problems.Remove(feed.Id);
            SaveCopy(feed.Id, text);
        }
        catch (Exception ex)
        {
            Problems[feed.Id] = Explain(ex);
            // Keep what we have, or fall back to the last saved copy
            if (!Loaded.ContainsKey(feed.Id) && ReadCopy(feed.Id) is { } saved)
            {
                try { Loaded[feed.Id] = await Task.Run(() => Parse(saved)); }
                catch (Exception) { /* the saved copy is broken too */ }
            }
        }
    }

    /// <summary>
    /// Reads a link or file the user wants to add. Returns the calendar's own name (if it has one)
    /// and the parsed calendar, or throws with a message that can be shown as is.
    /// </summary>
    public static async Task<(string? Name, IcalCalendar Calendar, string Text)> CheckAsync(string source)
    {
        string text;
        try
        {
            text = await DownloadAsync(source);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(Explain(ex), ex);
        }

        IcalCalendar calendar;
        try
        {
            calendar = await Task.Run(() => Parse(text));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("This doesn't look like a calendar. Copy the iCal link again.", ex);
        }

        var name = calendar.Properties["X-WR-CALNAME"]?.Value?.ToString()?.Trim();
        return (string.IsNullOrEmpty(name) ? null : name, calendar, text);
    }

    /// <summary>Starts showing a calendar that <see cref="CheckAsync"/> just read.</summary>
    public static void Accept(CalendarFeed feed, IcalCalendar calendar, string text)
    {
        Loaded[feed.Id] = calendar;
        Problems.Remove(feed.Id);
        SaveCopy(feed.Id, text);
        Updated?.Invoke();
    }

    /// <summary>Stops showing a calendar and deletes its saved copy.</summary>
    public static void Forget(string id)
    {
        Loaded.Remove(id);
        Problems.Remove(id);
        try { File.Delete(CopyPath(id)); } catch (Exception) { }
        Updated?.Invoke();
    }

    /// <summary>A name for a calendar that doesn't carry its own.</summary>
    public static string FallbackName(string source)
    {
        if (File.Exists(source))
            return Path.GetFileNameWithoutExtension(source);
        if (Uri.TryCreate(ToHttp(source), UriKind.Absolute, out var uri))
        {
            if (uri.Host.EndsWith("google.com", StringComparison.OrdinalIgnoreCase)) return "Google Calendar";
            if (uri.Host.EndsWith("icloud.com", StringComparison.OrdinalIgnoreCase)) return "iCloud Calendar";
            if (uri.Host.Contains("outlook", StringComparison.OrdinalIgnoreCase)) return "Outlook Calendar";
            return uri.Host;
        }
        return "Calendar";
    }

    /// <summary>Every event that happens between <paramref name="from"/> and <paramref name="to"/>, local time, sorted.</summary>
    public static IReadOnlyList<CalendarEntry> Between(DateTime from, DateTime to)
    {
        var list = new List<CalendarEntry>();
        foreach (var feed in Settings.Current.Calendars)
        {
            if (!Loaded.TryGetValue(feed.Id, out var calendar)) continue;
            try
            {
                // Start early, so long events that began before the window are found too
                var start = new CalDateTime(from.AddDays(-40).ToUniversalTime(), "UTC", true);
                var end = new CalDateTime(to.AddDays(1).ToUniversalTime(), "UTC", true);
                foreach (var occurrence in calendar.GetOccurrences(start, null).TakeWhileBefore(end))
                {
                    if (occurrence.Source is not CalendarEvent ev) continue;
                    if (string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;

                    var (s, e, allDay) = LocalTimes(occurrence.Period);
                    var entry = new CalendarEntry(
                        string.IsNullOrWhiteSpace(ev.Summary) ? "(No title)" : ev.Summary.Trim(),
                        s, e, allDay, ev.Location?.Trim() ?? "", feed.Color, feed.Name);
                    if (entry.Start < to && (entry.End > from || entry.Start >= from))
                        list.Add(entry);
                }
            }
            catch (Exception)
            {
                // One odd calendar shouldn't hide the others
            }
        }
        return list.OrderBy(e => e.Start.Date).ThenByDescending(e => e.AllDay).ThenBy(e => e.Start).ThenBy(e => e.Title).ToList();
    }

    private static (DateTime Start, DateTime End, bool AllDay) LocalTimes(Period period)
    {
        var start = period.StartTime;
        var end = period.EffectiveEndTime;
        if (!start.HasTime)
        {
            // All-day: the end date is the first day after the event
            var day = start.Date.ToDateTime(TimeOnly.MinValue);
            var last = end is { } e ? e.Date.ToDateTime(TimeOnly.MinValue) : day.AddDays(1);
            return (day, last > day ? last : day.AddDays(1), true);
        }
        var s = Local(start);
        return (s, end is { } en ? Local(en) : s, false);
    }

    /// <summary>A time with a zone becomes this PC's time; a "floating" time is already local.</summary>
    private static DateTime Local(CalDateTime time) =>
        time.IsFloating ? DateTime.SpecifyKind(time.Value, DateTimeKind.Local) : time.AsUtc.ToLocalTime();

    private static IcalCalendar Parse(string text)
    {
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Not an iCalendar file.");
        return IcalCalendar.Load(text) ?? throw new FormatException("Empty calendar.");
    }

    /// <summary>webcal:// links (what Apple gives) are plain https underneath.</summary>
    private static string ToHttp(string source)
    {
        source = source.Trim();
        return source.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + source["webcal://".Length..] : source;
    }

    private static async Task<string> DownloadAsync(string source)
    {
        if (File.Exists(source))
            return await File.ReadAllTextAsync(source);
        var link = ToHttp(source);
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException("Paste a link that starts with https:// or webcal://.");
        return await Http.GetStringAsync(uri);
    }

    private static string Explain(Exception ex) => ex switch
    {
        ArgumentException => ex.Message,
        FileNotFoundException or DirectoryNotFoundException => "The file is no longer there.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone } => "The link no longer works. Copy it again.",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "No access with this link. Check it's the secret or public link.",
        HttpRequestException { StatusCode: not null } => "The calendar server said no. Try again later.",
        HttpRequestException or TaskCanceledException => "No connection. Showing the last copy.",
        FormatException => "This doesn't look like a calendar. Copy the iCal link again.",
        _ => "Couldn't read this calendar.",
    };

    private static string CopyPath(string id) => Path.Combine(CacheFolder, id + ".ics");

    private static void SaveCopy(string id, string text)
    {
        try
        {
            Directory.CreateDirectory(CacheFolder);
            File.WriteAllText(CopyPath(id), text);
        }
        catch (Exception) { /* only a backup */ }
    }

    private static string? ReadCopy(string id)
    {
        try { return File.Exists(CopyPath(id)) ? File.ReadAllText(CopyPath(id)) : null; }
        catch (Exception) { return null; }
    }
}
