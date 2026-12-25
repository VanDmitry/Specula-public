using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using static Specula.Desktop.Instrument;
using Forms = System.Windows.Forms;

namespace Specula.Desktop;

public partial class MainWindow : Window
{
    internal readonly UiLab.PrecisionPanel Precision;
    private void Caption() => Title = $"SPECULA · Precision {Instrument.Version} · " + Precision.Status +
        (_historyOnly ? " · Только просмотр · F2 — выбрать журнал" : " · F2 — управление") + " · F3 — параметры";

    private void ShowParameters()
    {
        var board=Precision.Board;
        new ObservationDialog(board.State.InLatestSession && !external ? Precision.Parameters : null,_historyOnly,board.State.Empty?null:board.State.Time(board.State.Index),
            board.InHistory||external,_historyOnly?null:EditChannels,Archive,About,board.State){Owner=this}.ShowDialog();
    }

    private readonly IndicatorCheck LogonCheck = new() { Content = "Открывать SPECULA в трее при входе в Windows" };
    private readonly TextBlock LogonNote = Text("",14,"#C5B69F");
    private void Tools()
    {
        if (_historyOnly)
        {
            Archive();
            return;
        }
        ConfigureLogon();
        Management().ShowDialog();
    }
    private void Mark(string code)
        {
            try
            {
                ParticipantMark.Record(RuntimeState.Local, code);
                Notice.Show(this,"Отметка принята. Сборщик запишет её с исходным временем перед следующим раундом.","SPECULA");
            }
            catch(Exception) { Notice.Show(this,"Проверьте состояние наблюдения или дождитесь записи предыдущей отметки.","SPECULA"); }
        }

    private void DnsChoice()
    {
        if (_historyOnly || _monitor == null) return;
        try
        {
            var home = RuntimeState.Local;
            if (_monitor.Active || home.Mode == "running")
            {
                Notice.Show(this, "Сначала приостановите наблюдение и дождитесь завершения сбора.", "SPECULA");
                return;
            }
            var profile = RuntimeState.ReadConfig(home.Config);
            LocalObservation.ValidateTargets(profile);
            if (profile.DnsName == null)
            {
                Notice.Show(this, "В локальном профиле DNS отключён.", "SPECULA");
                return;
            }
            bool saved = LocalObservation.HasDnsPermission(home,profile);
            var choice = Notice.Show(this, saved
                ? $"Диагностика {profile.DnsName} через DNS Windows уже разрешена. Отозвать разрешение для текущего профиля?"
                : $"Разрешить диагностику {profile.DnsName} через DNS Windows в текущем профиле? Сервису может быть виден ваш IP.",
                "SPECULA", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes) return;
            if (_monitor.Active || home.Mode == "running" || RuntimeState.ReadConfig(home.Config) != profile)
                throw new InvalidOperationException();
            LocalObservation.SaveChoice(home, profile, !saved);
        }
        catch (Exception) { Notice.Show(this, "Не удалось подтвердить профиль. Проверьте состояние сбора.", "SPECULA"); }
    }

    private Forms.NotifyIcon? _tray;
    internal Forms.ContextMenuStrip? TrayMenu => _tray?.ContextMenuStrip;
    private Forms.ToolStripItem? _toggle;
    private IrisIcon.Owned? _icon;
    private Iris? _color;
    private int _pixels;
    private ObservationControl? _monitor;
    private Logon? _logon;
    private LogonState _logonState;
    private string _mode = "";
    private bool _exiting;
    private bool _prompt;
    private readonly DispatcherTimer _timer;
    private readonly bool _historyOnly;

    internal MainWindow(bool first)
    {
        InitializeComponent();
        string[] args = Environment.GetCommandLineArgs();
        string? Option(string name)
        {
            int index = Array.IndexOf(args, name);
            return index > 0 && index < args.Length - 1 ? args[index + 1] : null;
        }
        bool standalone = args.Contains("--history-only");
        _historyOnly = App.ReviewOnly || standalone;
        string journal = Option("--data") ?? (App.ReviewOnly ? Path.Combine(AppContext.BaseDirectory, "journal")
            : RuntimeState.Local.JournalPath);
        Precision = new(this, journal, _historyOnly || Option("--data") != null ? null :
            () => Checkpoint.Load<CollectorState>(Path.Combine(journal, "state", "collector.json")));
        liveJournal=journal;
        MinWidth=590;MinHeight=400;
        Content = Assemble();
        LogonCheck.Click += ChangeLogon;
        Width = Math.Min(1680, SystemParameters.WorkArea.Width);
        Height = Math.Min(930, SystemParameters.WorkArea.Height);
        Precision.StatusChanged += Caption;
        Caption();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F3 && !e.IsRepeat)
            {
                e.Handled = true;
                ShowParameters();
            }
            if (e.Key == System.Windows.Input.Key.F2 && !e.IsRepeat) { e.Handled = true; Tools(); }
        };
        if (!standalone)
        {
            if (!_historyOnly) _monitor = new(RuntimeState.Local, App.StartWatcher);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть SPECULA", null, (_, _) => RestoreWindow());
            _toggle = menu.Items.Add("Приостановить мониторинг", null, (_, _) => Toggle());
            menu.Items.Add("Параметры наблюдения", null, (_, _) => { RestoreWindow(); ShowParameters(); });
            menu.Items.Add(_historyOnly ? "Выбрать журнал" : "Управление наблюдением", null, (_, _) => { RestoreWindow(); Tools(); });
            if (!_historyOnly) menu.Items.Add("Остановить наблюдение и выйти…", null, (_, _) => Finish(false));
            menu.Items.Add(_historyOnly ? "Выход" : "Выйти из интерфейса без остановки сбора", null, (_, _) => ExitWindow());
            menu.Opening += (_, _) => Pulse();
            _tray = new Forms.NotifyIcon { ContextMenuStrip = menu };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreWindow(); };
            if (App.ReviewOnly)
            {
                _toggle.Enabled = false;
                _icon = IrisIcon.Load(Iris.Unknown, Forms.SystemInformation.SmallIconSize.Width);
                _tray.Icon = _icon.Value;
                _tray.Text = "SPECULA · Только просмотр · Без управления сбором";
            }
            if (first && !App.ReviewOnly) ConfigureLogon(LogonChange.FirstConsent);
            Pulse();
            _tray.Visible = true;
        }
        _timer = new DispatcherTimer { Interval = ObservationParameters.UiPoll };
        Closed += (_, _) => DisposeTray();
        if (_historyOnly) return;
        _timer.Tick += (_, _) => Pulse();
        _timer.Start();
        var clock=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        // Atomic renames can start and complete a fast local round between
        // timer ticks. Read the new head, never infer a start from a timeout.
        FileSystemWatcher? changes=null;
        void Observe(){
            ReadClock();
            if(changes!=null || !Precision.Board.Live)return;
            var folder=Path.Combine(liveJournal,"state");
            if(!Directory.Exists(folder))return;
            try{
                changes=new FileSystemWatcher(folder,"collector.json"){NotifyFilter=NotifyFilters.FileName};
                changes.Renamed+=(_,_)=>Dispatcher.InvokeAsync(ReadClock);
                changes.Created+=(_,_)=>Dispatcher.InvokeAsync(ReadClock);
                changes.EnableRaisingEvents=true;
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){
                changes?.Dispose();changes=null;
            }
        }
        clock.Tick+=(_,_)=>Observe();
        void RefreshClock(){
            clock.IsEnabled=IsVisible && WindowState!=WindowState.Minimized;
            if(clock.IsEnabled)Observe();
            else{changes?.Dispose();changes=null;}
        }
        IsVisibleChanged+=(_,_)=>RefreshClock();
        StateChanged+=(_,_)=>RefreshClock();
        Closed+=(_,_)=>{clock.Stop();changes?.Dispose();};
    }

    private void ExitWindow()
    {
        if (_prompt || _monitor?.Closing == true) return;
        _exiting = true;
        Close();
    }

    private void HideWindow(object sender, RoutedEventArgs e)
    {
        if (_tray == null) return;
        Hide();
        ShowInTaskbar = false;
    }

    internal void RestoreWindow()
    {
        if (_exiting || _monitor?.Closing == true) return;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Pulse()
    {
        if (_tray == null || _toggle == null || _monitor == null || _exiting || ((App)Application.Current).Ending) return;
        Display state;
        try
        {
            if (ObserverExit.Requested(RuntimeState.Local))
            {
                if (_timer == null || _prompt || _monitor.Closing || !IsEnabled ||
                    _monitor.Active || RuntimeState.Local.Mode != "stopped") return;
                _exiting = true;
                Application.Current.Shutdown();
                return;
            }
            state = _monitor.Tick(DateTimeOffset.UtcNow);
        }
        catch (Exception)
        {
            state = new(Iris.Unknown, "SPECULA · проверьте настройки мониторинга", RuntimeState.Local.Mode, true);
        }
        _mode = state.Mode;
        try {Current=ObservationView.Read(RuntimeState.Local,state,_monitor.Active,DateTimeOffset.UtcNow);}
        catch(Exception){Current=new("ОШИБКА СБОРА","—","Проверьте параметры",false,false,false);}
        UpdateIndicators();
        if (!_prompt && _mode=="running") ContactQuestion();
        _toggle.Text = _mode == "running" ? "Приостановить мониторинг" : "Продолжить мониторинг";
        _toggle.Enabled = state.CanToggle && !_monitor.Closing && !_prompt;
        _tray.Text = state.Text;
        int pixels = Forms.SystemInformation.SmallIconSize.Width;
        if (_color == state.Color && _pixels == pixels) return;
        var next = IrisIcon.Load(state.Color, pixels);
        try { _tray.Icon = next.Value; }
        catch { next.Dispose(); throw; }
        _icon?.Dispose();
        _icon = next;
        _color = state.Color;
        _pixels = pixels;
    }

    private void ContactQuestion(bool explicitRequest=false)
    {
        try
        {
            var home=RuntimeState.Local;
            var link=Delivery.Participation.Active(home);
            if (link==null)
            {
                if(explicitRequest) Notice.Show(this,"Обмен с центром отключён или приостановлен.","SPECULA");
                return;
            }
            var current=link.Clock(home).Load().Evaluate(DateTimeOffset.UtcNow);
            if (current.Pending==Delivery.ContactNotice.None)
            {
                if(explicitRequest) Notice.Show(this,
                    Delivery.ContactSummary.Read(home,link,DateTimeOffset.UtcNow).Display(),"SPECULA");
                return;
            }
            var path=home.PathFor("notified");
            var previous=Checkpoint.Current<Delivery.ContactState>(path);
            if(!explicitRequest && previous?.NoticeKey==current.NoticeKey && previous.Pending==current.Pending) return;
            _prompt=true;
            var message=current.Pending switch
            {
                Delivery.ContactNotice.Restored=>"Связь с центром восстановлена. Защитная остановка измерений сохраняется.",
                _=>"Более 30 суток нет подтверждения центра. Измерения остановлены. Журналы сохранены."
            };
            Checkpoint.Replace(path,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(current,Json.Options));
            Notice.Show(message,"SPECULA",MessageBoxButton.OK,MessageBoxImage.Information,MessageBoxResult.OK);
        }
        catch(Exception) { /* Unavailable state never implies acceptance. */ }
        finally { _prompt=false; }
    }

    private void Toggle()
    {
        try
        {
            _monitor!.Toggle(_mode);
            Pulse();
        }
        catch (Exception ex) { Notice.Show(ex.Message, "SPECULA"); }
    }

    private void ConfigureLogon(LogonChange? change = null)
    {
        try
        {
            _logon ??= Logon.ForInstalledDesktop();
            _logonState = _logon == null ? LogonState.Unavailable :
                change.HasValue ? _logon.Change(RuntimeState.Local, change.Value) : _logon.Read();
            LogonNote.Text = _logonState switch
            {
                LogonState.Unavailable => "Автозапуск доступен в установленной версии для основного профиля.",
                LogonState.Legacy => "Можно заменить прежнее задание C1 после завершения сбора.",
                LogonState.Blocked => "Обнаружено другое задание SPECULA. Согласуйте переход до включения автозапуска.",
                LogonState.Enabled => "При входе откроется значок. Пауза и остановка сохраняются.",
                _ => "Автозапуск отключён."
            };
        }
        catch (Exception)
        {
            _logonState = LogonState.Unavailable;
            LogonNote.Text = "Не удалось проверить автозапуск. Проверьте задание Windows.";
            if (change != null) Notice.Show(LogonNote.Text, "SPECULA");
        }
        LogonCheck.IsEnabled = _logonState is LogonState.Missing or LogonState.Enabled or LogonState.Legacy;
        LogonCheck.IsChecked = _logonState == LogonState.Enabled;
    }

    private void ChangeLogon(object sender, RoutedEventArgs e)
    {
        if (_logonState == LogonState.Legacy)
        {
            if (_monitor!.Active || RuntimeState.Local.Mode == "running")
            {
                Notice.Show("Сначала приостановите мониторинг и дождитесь завершения сбора.", "SPECULA");
                ConfigureLogon();
                return;
            }
            if (Confirm("Заменить прежнее задание C1 запуском в трей при входе в Windows?"))
                ConfigureLogon(LogonChange.ReplaceLegacy);
            else ConfigureLogon();
        }
        else ConfigureLogon(LogonCheck.IsChecked == true ? LogonChange.Enable : LogonChange.Disable);
    }

    private static bool Confirm(string message) => Notice.Show(message, "SPECULA", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;


    private async void Finish(bool withdraw)
    {
        if (_historyOnly) { ExitWindow(); return; }
        if (_monitor == null || _prompt || _monitor.Closing) return;
        _prompt = true;
        try
        {
            if (!Confirm(withdraw
                ? "Прекратить участие, сбор и передачу? История сохранится. Для возвращения потребуется новое согласие."
                : "Завершить SPECULA и остановить мониторинг? Для возобновления выберите «Продолжить мониторинг».")) return;
            bool stopped = await _monitor.FinishAsync(true, withdraw, ObservationParameters.GuiStop);
            if (withdraw)
            {
                ConfigureLogon();
                if (_logonState == LogonState.Enabled) ConfigureLogon(LogonChange.Disable);
            }
            if (!stopped)
            {
                Notice.Show("Остановка пока не подтверждена. Проверьте состояние и повторите выход.", "SPECULA");
                return;
            }
            _exiting = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex) { Notice.Show(ex.Message, "SPECULA"); }
        finally { _prompt = false; Pulse(); }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && ObservationControl.HideOnClose(_tray == null, _exiting || ((App)Application.Current).Ending))
        {
            e.Cancel = true;
            HideWindow(this, new());
        }
    }

    internal void DisposeTray()
    {
        _timer.Stop();
        Precision.Dispose();
        if (_tray == null) return;
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        _tray = null;
        _icon?.Dispose();
    }
}
