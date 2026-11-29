using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Widglass.Services;

namespace Widglass.Widgets;

/// <summary>
/// Calendar widget. The date comes from this PC, shown as dd/mm/yyyy;
/// the week starts on the PC's first day of the week.
/// Events from imported calendars show as dots; clicking a day opens a small window with its events.
/// The arrows move to other months; clicking the title (or a few idle minutes) comes back to today.
/// </summary>
public partial class CalendarView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private DateTime _shownDay;
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1); // first day of the month on show
    private DateTime _lastBrowse; // when the arrows were last used
    private IReadOnlyList<CalendarEntry> _monthEvents = [];
    private DateTime? _popupDay;

    public CalendarView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) =>
        {
            if (DateTime.Today != _shownDay) ShowMonth(DateTime.Today); // roll over at midnight
            // After a few idle minutes on another month, come back to this one
            else if (!IsCurrentMonth && !DayPopup.IsOpen && DateTime.Now - _lastBrowse > TimeSpan.FromMinutes(3))
                ShowMonth(DateTime.Today);
            _ = CalendarService.RefreshIfDueAsync();
        };
        Loaded += (_, _) =>
        {
            CalendarService.Updated += OnEventsUpdated;
            Render();
            _timer.Start();
            _ = CalendarService.RefreshIfDueAsync();
        };
        Unloaded += (_, _) =>
        {
            CalendarService.Updated -= OnEventsUpdated;
            _timer.Stop();
            DayPopup.IsOpen = false;
        };

        DayPopup.PlacementTarget = this;
        DayPopup.CustomPopupPlacementCallback = PlacePopup;
        DayPopup.Closed += (_, _) => _popupDay = null;
    }

    private void OnEventsUpdated()
    {
        Render();
        if (_popupDay is { } day) FillPopup(day);
    }

    private bool IsCurrentMonth => _month.Year == DateTime.Today.Year && _month.Month == DateTime.Today.Month;

    private void ShowMonth(DateTime day)
    {
        _month = new DateTime(day.Year, day.Month, 1);
        DayPopup.IsOpen = false;
        Render();
    }

    private void Render()
    {
        var today = DateTime.Today;
        _shownDay = today;
        var first = _month;

        if (IsCurrentMonth)
        {
            // This month: today's weekday and date
            DayText.Text = today.ToString("dddd", CultureInfo.InvariantCulture).ToUpperInvariant();
            DateText.Text = today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        }
        else
        {
            // Another month: its year and name; clicking the title comes back to today
            DayText.Text = first.ToString("yyyy", CultureInfo.InvariantCulture);
            DateText.Text = first.ToString("MMMM", CultureInfo.InvariantCulture);
        }
        Title.Cursor = IsCurrentMonth ? null : Cursors.Hand;
        Title.ToolTip = IsCurrentMonth ? null : "Back to today";

        _monthEvents = CalendarService.Between(first, first.AddMonths(1));

        MonthGrid.Children.Clear();
        var firstDayOfWeek = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        // Brush keys, so the text follows light/dark mode
        const string soft = "InkSoftBrush";
        const string ink = "InkBrush";

        // Weekday letters
        for (var i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)firstDayOfWeek + i) % 7);
            MonthGrid.Children.Add(Cell(CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day)[..1], soft, bold: true));
        }

        // Blank cells before the 1st
        var offset = ((int)first.DayOfWeek - (int)firstDayOfWeek + 7) % 7;
        for (var i = 0; i < offset; i++)
            MonthGrid.Children.Add(new Border());

        // Days
        var days = DateTime.DaysInMonth(first.Year, first.Month);
        for (var d = 1; d <= days; d++)
        {
            var date = new DateTime(first.Year, first.Month, d);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var colors = _monthEvents.Where(e => e.IsOn(date)).Select(e => e.Color).Distinct().Take(3).ToList();
            MonthGrid.Children.Add(DayCell(date, date == today, weekend ? soft : ink, colors));
        }

        // Keep 6 rows so the widget never changes height
        while (MonthGrid.Children.Count < 7 * 7)
            MonthGrid.Children.Add(new Border());
    }

    /// <param name="brushKey">Theme brush for the text, or null to keep it white.</param>
    private static TextBlock Cell(string text, string? brushKey, bool bold)
    {
        var cell = new TextBlock
        {
            Text = text,
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = bold ? FontWeights.Bold : FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (brushKey is not null)
            cell.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return cell;
    }

    /// <summary>A day: its number (in a gradient circle if it's today) and up to three event dots.</summary>
    private Grid DayCell(DateTime date, bool isToday, string brushKey, IReadOnlyList<string> colors)
    {
        // Transparent background so the whole cell can be clicked
        var cell = new Grid { Tag = date, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        if (isToday)
        {
            cell.Children.Add(new Ellipse
            {
                Width = 21, Height = 21,
                Fill = (Brush)FindResource("LogoGradient"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var number = Cell(date.Day.ToString(CultureInfo.InvariantCulture), isToday ? null : brushKey, bold: isToday);
        cell.Children.Add(number);

        if (colors.Count > 0)
        {
            // Lift the number a little so the dots fit under it
            number.Margin = new Thickness(0, 0, 0, isToday ? 3 : 4);
            var dots = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, isToday ? 1.5 : 0),
                IsHitTestVisible = false,
            };
            foreach (var color in colors)
                dots.Children.Add(new Ellipse
                {
                    Width = 4, Height = 4,
                    Margin = new Thickness(0.75, 0, 0.75, 0),
                    Fill = isToday ? Brushes.White : BrushFrom(color),
                });
            cell.Children.Add(dots);
        }
        return cell;
    }

    /// <summary>
    /// Called by the widget window when the card was clicked without dragging it.
    /// Opens the events of the day under <paramref name="point"/> (in this view's coordinates).
    /// </summary>
    public void ClickAt(Point point)
    {
        var hit = InputHitTest(point) as DependencyObject;
        while (hit is not null && hit != this)
        {
            if (hit is FrameworkElement { Tag: DateTime day })
            {
                ShowDay(day);
                return;
            }
            if (hit == PreviousMonth || hit == NextMonth)
            {
                _lastBrowse = DateTime.Now;
                ShowMonth(_month.AddMonths(hit == NextMonth ? 1 : -1));
                return;
            }
            if (hit == Title && !IsCurrentMonth)
            {
                ShowMonth(DateTime.Today);
                return;
            }
            hit = VisualTreeHelper.GetParent(hit);
        }
        DayPopup.IsOpen = false;
    }

    private void ShowDay(DateTime day)
    {
        if (DayPopup.IsOpen && _popupDay == day)
        {
            DayPopup.IsOpen = false; // a second click on the same day closes it
            return;
        }
        FillPopup(day);
        _popupDay = day;
        DayPopup.IsOpen = false; // re-open so it's placed again
        DayPopup.IsOpen = true;
    }

    private void FillPopup(DateTime day)
    {
        PopupWeekday.Text = day.ToString("dddd", CultureInfo.InvariantCulture).ToUpperInvariant();
        PopupDate.Text = day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        var rows = _monthEvents.Where(e => e.IsOn(day)).Select(e => new EventRow(e, day)).ToList();
        EventList.ItemsSource = rows;
        EventList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        NoEvents.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        NoEvents.Text = Settings.Current.Calendars.Count > 0
            ? "No events this day."
            : "No events. Add your Google or Apple calendar in the Calendar settings.";
    }

    /// <summary>Puts the small window beside the widget card: to its right, or to its left if there's no room.</summary>
    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        // The sizes WPF hands over can be in screen pixels; work in the same unit.
        var scale = ActualWidth > 0 ? targetSize.Width / ActualWidth : 1;
        // This view sits 18 px inside the card, the popup's card 16 px inside its window; leave a 10 px gap.
        const double inset = 18, popupInset = 16, gap = 10;
        var y = -(inset + popupInset) * scale;
        return
        [
            new(new Point(targetSize.Width + (inset + gap - popupInset) * scale, y), PopupPrimaryAxis.Horizontal),
            new(new Point(-popupSize.Width - (inset + gap - popupInset) * scale, y), PopupPrimaryAxis.Horizontal),
        ];
    }

    private static readonly Dictionary<string, SolidColorBrush> ColorBrushes = [];

    private static SolidColorBrush BrushFrom(string color)
    {
        if (ColorBrushes.TryGetValue(color, out var brush)) return brush;
        try { brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
        catch (FormatException) { brush = new SolidColorBrush(Color.FromRgb(0xFF, 0x5F, 0xA8)); }
        brush.Freeze();
        return ColorBrushes[color] = brush;
    }

    /// <summary>One line in the day's window.</summary>
    private sealed class EventRow(CalendarEntry entry, DateTime day)
    {
        public string Title => entry.Title;
        public string Location => entry.Location;
        public Visibility LocationVisibility => entry.Location.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Brush Color => BrushFrom(entry.Color);
        public string When => Describe(entry, day) + (Settings.Current.Calendars.Count > 1 ? " · " + entry.Calendar : "");

        private static string Describe(CalendarEntry e, DateTime day)
        {
            static string T(DateTime t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
            var nextDay = day.AddDays(1);
            if (e.AllDay)
                return e.End > nextDay ? "All day · until " + e.End.AddDays(-1).ToString("dd/MM", CultureInfo.InvariantCulture) : "All day";
            var startsToday = e.Start >= day;
            var endsToday = e.End <= nextDay;
            if (startsToday && endsToday)
                return e.End > e.Start ? $"{T(e.Start)} – {T(e.End)}" : T(e.Start);
            if (startsToday) return "From " + T(e.Start);
            if (endsToday) return "Until " + T(e.End);
            return "All day";
        }
    }
}
