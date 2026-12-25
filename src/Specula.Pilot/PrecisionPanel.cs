using System.Windows.Input;
using System.Windows.Threading;

namespace Specula.UiLab;

public sealed class PrecisionPanel : Grid, IDisposable
{
    private readonly Window owner;
    private readonly Bank bank;
    private readonly ScrollViewer view;
    private readonly DispatcherTimer poll = new() { Interval = ObservationParameters.UiPoll };
    private JournalFeed feed;
    private HistoryWindow? history;
    private readonly Func<CollectorState?>? localSnapshot;
    public ObservationParameters? Parameters { get; private set; }
    private bool reading, disposed;
    private Reading[]? last;
    private bool? incomplete;
    private DateTimeOffset? latest;
    internal Board Board { get; }
    internal int Reads { get; private set; }
    internal bool Polling => poll.IsEnabled;
    public string Status { get; private set; } = "Чтение журнала";
    public event Action? StatusChanged;

    public PrecisionPanel(Window owner, string directory, Func<CollectorState?>? localSnapshot = null)
    {
        this.owner = owner;
        this.localSnapshot = localSnapshot;
        feed = new(directory,lampHistory:true);
        UseLayoutRounding = SnapsToDevicePixels = true;
        Background = Skin.Ink("#0A0C0E");
        var root = AppContext.BaseDirectory;
        var files = new Sources(Path.Combine(root, "Art"), Path.Combine(root, "Gauge"));
        bank = new(files);
        var local=RuntimeState.Local.Root;
        Board = new(files, bank, PrecisionSeries.FromObservations([], DateTimeOffset.UtcNow),
            local.Length==0?null:Path.Combine(local,"View","lines.v1"));
        Board.OpenHistory=()=>{
            if(history!=null){history.WindowState=WindowState.Normal;history.Activate();return;}
            history=new HistoryWindow(feed,Board.State.Archive,files){Owner=owner};
            history.Closed+=(_,_)=>history=null;
            history.Show();
        };
        view = new ScrollViewer
        {
            Content = Board, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Top, Focusable = false
        };
        var scrollSkin = new ResourceDictionary
        {
            Source = new Uri("/Specula.Pilot;component/InstrumentScroll.xaml", UriKind.Relative)
        };
        view.Style = (Style)scrollSkin[typeof(ScrollViewer)];
        Children.Add(view);
        IsVisibleChanged += (_, _) => Activity();
        Loaded += (_, _) => Activity();
        view.ScrollChanged += (_, e) => { if (e.ViewportWidthChange != 0) LayoutBoard(); };
        owner.DpiChanged += Dpi;
        owner.StateChanged += Activity;
        owner.PreviewKeyDown += Key;
        poll.Tick += (_, _) =>
        {
            Board.AdvanceLamps(DateTimeOffset.UtcNow);
            Read();
        };
    }

    private bool Active => !disposed && IsLoaded && IsVisible && owner.IsVisible && owner.WindowState != WindowState.Minimized;
    private void Dpi(object sender, DpiChangedEventArgs e) => Dispatcher.InvokeAsync(LayoutBoard);
    private void LayoutBoard()
    {
        if (Active && view.ViewportWidth > 0) Board.LayoutAt(view.ViewportWidth, VisualTreeHelper.GetDpi(this).DpiScaleX);
    }

    private void Activity(object? sender = null, EventArgs? e = null)
    {
        if (disposed) return;
        bool active = Active;
        if (active) LayoutBoard();
        Board.SetVisible(active);
        if (!active) poll.Stop();
        else if (!poll.IsEnabled) { poll.Start(); Read(); }
    }

    public void ChangeSource(string directory)
    {
        history?.Close();
        feed = new(directory,lampHistory:true);
        Parameters = null;
        last = null;
        Board.SetAuto(false);
        Board.Update(PrecisionSeries.FromObservations([], DateTimeOffset.UtcNow));
        SetStatus("Чтение журнала");
        Read();
    }

    private void SetStatus(string status)
    {
        if (Status == status) return;
        Status = status;
        StatusChanged?.Invoke();
    }

    private async void Read()
    {
        if (reading || !Active) return;
        reading = true;
        var source = feed;
        bool archive=Board.State.Archive;
        try
        {
            Reads++;
            var (snapshot, series) = await Task.Run(() =>
            {
                var result = source.Read();
                CollectorState? state = null;
                try { state = localSnapshot?.Invoke(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // A missing collector snapshot cannot prove the settings of this session.
                }
                return (result, PrecisionSeries.FromObservations(result.Rows, DateTimeOffset.UtcNow, state,
                    lampHistory:result.LampHistory,archiveTail:archive));
            });
            if (!Active || source != feed) { last = null; return; }
            // Freshness can expire even if no bytes were written.
            var edge = series.Scene.Samples[^1];
            if (!snapshot.Changed && Parameters == series.Parameters && Board.State.ConfirmedRound == series.ConfirmedRound
                && latest == edge.At && last != null && edge.Readings.SequenceEqual(last)
                && incomplete == snapshot.Incomplete && !Board.State.LampEdgeChanged(series)) return;
            Parameters = series.Parameters;
            Board.Update(series);
            if(snapshot.Changed)history?.JournalChanged();
            latest = edge.At;
            last = edge.Readings;
            incomplete = snapshot.Incomplete;
            SetStatus(Board.State.Empty
                ? (snapshot.Incomplete ? "Журнал недоступен или неполон" : "Нет измерений")
                : (snapshot.Incomplete ? "Неполный журнал" : "Локальный журнал") +
                    (series.LatestIncomplete ? " · незавершённый раунд " : " · последний раунд ") +
                    edge.At.ToString("dd.MM HH:mm:ss"));
        }
        finally
        {
            reading = false;
            if (source != feed && Active) Read();
        }
    }

    private void Key(object sender, KeyEventArgs e)
    {
        if (!Active || Board.Dial.IsKeyboardFocused || Keyboard.Modifiers != ModifierKeys.None) return;
        int? next = e.Key switch
        {
            System.Windows.Input.Key.Left => Board.State.Index - 1, System.Windows.Input.Key.Right => Board.State.Index + 1,
            System.Windows.Input.Key.Home => 0, System.Windows.Input.Key.End => Board.State.Last, _ => null
        };
        if (next.HasValue) { Board.SetAuto(false); Board.At(next.Value); e.Handled = true; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        history?.Close();
        owner.StateChanged -= Activity;
        owner.DpiChanged -= Dpi;
        owner.PreviewKeyDown -= Key;
        poll.Stop();
        Board.SetVisible(false);
        bank.Dispose();
    }
}
