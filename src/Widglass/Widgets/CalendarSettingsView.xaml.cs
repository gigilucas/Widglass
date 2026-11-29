using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Widglass.Services;

namespace Widglass.Widgets;

public partial class CalendarSettingsView : UserControl
{
    private bool _busy;

    public CalendarSettingsView()
    {
        InitializeComponent();

        TodayText.Text = "Today: " + DateTime.Today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        WeekStartText.Text = CultureInfo.InvariantCulture.DateTimeFormat
            .GetDayName(CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek);

        Loaded += (_, _) =>
        {
            CalendarService.Updated += ShowCalendars;
            ShowCalendars();
            _ = CalendarService.RefreshIfDueAsync(); // so the event counts show even with the widget off
        };
        Unloaded += (_, _) => CalendarService.Updated -= ShowCalendars;
    }

    private void ShowCalendars()
    {
        var feeds = Settings.Current.Calendars;
        CalendarList.ItemsSource = feeds.Select(f => new CalendarRow(f)).ToList();
        CalendarList.Visibility = feeds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = feeds.Count switch { 0 => "None yet", 1 => "1 calendar", var n => $"{n} calendars" };
    }

    private void LinkBox_TextChanged(object sender, TextChangedEventArgs e) =>
        LinkHint.Visibility = LinkBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void LinkBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = AddAsync(LinkBox.Text, fromBox: true);
    }

    private void AddLink_Click(object sender, RoutedEventArgs e) => _ = AddAsync(LinkBox.Text, fromBox: true);

    private void ImportFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Pick a calendar file",
            Filter = "Calendar files (*.ics)|*.ics|All files|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            _ = AddAsync(dialog.FileName, fromBox: false);
    }

    private async Task AddAsync(string source, bool fromBox)
    {
        source = source.Trim();
        if (_busy) return;
        if (source.Length == 0)
        {
            Status("Paste the calendar's link first.");
            return;
        }
        if (Settings.Current.Calendars.Any(c => string.Equals(c.Source, source, StringComparison.OrdinalIgnoreCase)))
        {
            Status("This calendar is already on the list.");
            return;
        }

        SetBusy(true);
        Status("Reading the calendar...");
        try
        {
            var (name, calendar, text) = await CalendarService.CheckAsync(source);
            var feed = new CalendarFeed
            {
                Name = name ?? CalendarService.FallbackName(source),
                Source = source,
                Color = NextColor(),
            };
            Settings.Current.AddCalendar(feed);
            Settings.Current.Save();
            CalendarService.Accept(feed, calendar, text);

            if (fromBox) LinkBox.Clear();
            var count = calendar.Events.Count;
            Status($"Added {feed.Name} ({count} {(count == 1 ? "event" : "events")}).");
        }
        catch (InvalidOperationException ex)
        {
            Status(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id }) return;
        Settings.Current.RemoveCalendar(id);
        Settings.Current.Save();
        CalendarService.Forget(id);
        StatusText.Visibility = Visibility.Collapsed;
    }

    /// <summary>The first palette color no calendar uses yet.</summary>
    private static string NextColor()
    {
        var used = Settings.Current.Calendars.Select(c => c.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return CalendarService.Palette.FirstOrDefault(c => !used.Contains(c))
               ?? CalendarService.Palette[Settings.Current.Calendars.Count % CalendarService.Palette.Length];
    }

    private void Status(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        AddLinkButton.IsEnabled = ImportButton.IsEnabled = !busy;
        AddLinkButton.Opacity = ImportButton.Opacity = busy ? 0.5 : 1;
    }

    /// <summary>One imported calendar in the list.</summary>
    private sealed class CalendarRow(CalendarFeed feed)
    {
        public string Id => feed.Id;
        public string Name => feed.Name;
        public string Source => File.Exists(feed.Source) ? feed.Source : "Link: " + Shorten(feed.Source);

        public Brush Color
        {
            get
            {
                try { return new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(feed.Color)); }
                catch (FormatException) { return Brushes.HotPink; }
            }
        }

        public string Detail
        {
            get
            {
                var count = CalendarService.EventCount(feed.Id);
                var kind = File.Exists(feed.Source) ? "File" : CalendarService.FallbackName(feed.Source).Replace(" Calendar", "");
                if (CalendarService.Problem(feed.Id) is { } problem)
                    return problem;
                return count is { } n ? $"{kind} · {n} {(n == 1 ? "event" : "events")}" : $"{kind} · Loading...";
            }
        }

        /// <summary>Secret links shouldn't be shown in full.</summary>
        private static string Shorten(string link) =>
            Uri.TryCreate(link.Replace("webcal://", "https://"), UriKind.Absolute, out var uri) ? uri.Host + "/…" : "…";
    }
}
