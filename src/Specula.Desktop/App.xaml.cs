using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Specula.Desktop;

public partial class App : Application
{
#if PILOT_RUNTIME
    internal static readonly bool ReviewOnly = false;
#else
    internal static readonly bool ReviewOnly = true;
#endif
    private WindowLease? _lease;
    private System.Threading.EventWaitHandle? _show;
    private System.Threading.RegisteredWaitHandle? _listener;

    private bool OpenReview(string[] args)
    {
        if (args is ["--history-only", ..]) args = args[1..];
        if (args is not ([] or ["--data", _])) return false;
        if (args.Length == 2 && !System.IO.Path.IsPathFullyQualified(args[1])) return false;
        if (Environment.GetCommandLineArgs().Contains("--history-only")) return true;

        // A preview never takes the production instance lock or creates a profile.
        string source = args.Length == 2 ? System.IO.Path.GetFullPath(args[1]) : AppContext.BaseDirectory;
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(source.ToUpperInvariant())));
        _show = new(false, System.Threading.EventResetMode.AutoReset, @"Local\Specula.Preview." + key, out bool own);
        if (!own) { _show.Set(); return false; }
        _listener = System.Threading.ThreadPool.RegisterWaitForSingleObject(_show, (_, _) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (!Ending && MainWindow is MainWindow window) window.RestoreWindow();
            }), null, -1, false);
        return true;
    }
    internal Action<MainWindow>? BeforeShow { get; init; }
    internal bool Ending { get; private set; }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Ending = true;
        base.OnSessionEnding(e);
        Ending = !e.Cancel;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        (MainWindow as MainWindow)?.DisposeTray();
        _listener?.Unregister(null);
        _show?.Dispose();
        _lease?.Dispose();
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool watch = e.Args.Contains("--watch");
        bool silent = e.Args.Contains("--tray");
        bool history = e.Args.Contains("--history-only");
        try
        {
            if (ReviewOnly)
            {
                if (!OpenReview(e.Args)) { Shutdown(2); return; }
                MainWindow = new MainWindow(false);
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                BeforeShow?.Invoke((MainWindow)MainWindow);
                MainWindow.Show();
                return;
            }
            if ((watch || silent) && e.Args.Length != 1) { Shutdown(2); return; }
            if (watch)
            {
                Shutdown(await new RuntimeWatcher(RuntimeState.Local).RunAsync());
                return;
            }
            bool first = false;
            if (!history)
            {
                if (e.Args.Contains("--config") || e.Args.Contains("--data"))
                    throw new InvalidOperationException("Для отдельного профиля задайте SPECULA_D01_HOME или откройте --history-only.");
                var runtime = RuntimeState.Local;
                if (silent && !ObservationControl.AllowSilent(runtime,
                    Environment.GetEnvironmentVariable("SPECULA_D01_HOME") != null ||
                    Environment.GetEnvironmentVariable("SPECULA_HOME") != null))
                {
                    Shutdown();
                    return;
                }
                _lease = WindowLease.Acquire(runtime, silent, () =>
                {
                    if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!Ending && MainWindow is MainWindow window) window.RestoreWindow();
                    }));
                });
                if (_lease == null) { Shutdown(); return; }
                var id = silent ? runtime.Identity!.NodeId : runtime.Initialize();
                var decision = runtime.Consent;
                if (!RuntimeState.Permitted(decision, id, DateTimeOffset.UtcNow))
                {
                    if (silent) { Shutdown(); return; }
                    if (decision?.Status is "declined" or "withdrawn" && !e.Args.Contains("--participate") &&
                        Notice.Show("Участие отключено. Открыть условия для нового решения?", "Участие",
                            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)!=MessageBoxResult.Yes)
                    { Shutdown(); return; }
                    var terms=ParticipationDialog();
                    bool accepted=terms.ShowDialog()==true;
                    if(!accepted && terms.Tag is not "declined"){Shutdown();return;}
                    runtime.Decide(id, accepted ? "accepted" : "declined");
                    if (!accepted) { Shutdown(); return; }
                    first = decision?.AcceptedAtUtc == null;
                }
                if (!silent) runtime.EnsureProfile();
            }
            var window = new MainWindow(first);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            BeforeShow?.Invoke(window);
            if (!silent) window.Show();
        }
        catch (Exception ex)
        {
            if (BeforeShow != null) throw;
            if (!watch && !silent) Notice.Show(ex.Message, "Specula");
            Shutdown(2);
        }
    }

    internal static Func<bool> StartWatcher()
    {
        var child = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Specula.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--watch" }
        }) ?? throw new InvalidOperationException("Наблюдатель не запущен.");
        bool exited = false;
        return () =>
        {
            if (exited) return false;
            if (!child.HasExited) return true;
            child.Dispose();
            exited = true;
            return false;
        };
    }



    internal static Window ParticipationDialog()
    {
        const string terms = """
            SPECULA LAB

            Участие в исследовательской обсерватории

            Эта сборка сохраняет в локальном журнале состояние сетевых интерфейсов, время, результаты и ошибки проверок. В зависимости от профиля возможны проверки DNS, SSH и HTTPS. При обращении к настроенным целям их серверы видят сетевой адрес подключения.

            По умолчанию журнал остаётся на этом компьютере. Для передачи новых наблюдений в центр домашней сети потребуется отдельное согласие в меню F2. Сбор можно приостановить или отключить. Отзыв согласия прекращает передачу и сохраняет накопленные измерения.
            """;
        var body = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Window
        {
            Background = System.Windows.Media.Brushes.Black,
            Foreground = System.Windows.Media.Brushes.White,
            Title = "Specula Lab", Width = 620, Height = Math.Min(630, SystemParameters.WorkArea.Height),
            MaxWidth = SystemParameters.WorkArea.Width, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        body.Children.Add(new TextBlock { Text = terms, TextWrapping = TextWrapping.Wrap, FontSize = 15 });
        body.Children.Add(new TextBlock
        {
            Text = "При создании нового профиля включены только локальные показания Windows. После согласия SPECULA будет открываться в трее при входе в Windows. Автозапуск можно отключить в настройках.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 16)
        });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var decline = new GlassKey { Content = "Отказаться и выйти", IsCancel = true };
        var accept = new GlassKey { Content = "Принять и начать", Bright=true };
        decline.Click += (_,_)=>dialog.Tag="declined";
        accept.PreviewKeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter)e.Handled=true;};
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(decline);
        buttons.Children.Add(accept);
        body.Children.Add(buttons);
        Specula.UiLab.ParticipationFace.Apply(dialog, body, decline, accept);
        var panel=(Grid)dialog.Content;
        dialog.Content=null;
        dialog.Width=Math.Min(840,SystemParameters.WorkArea.Width);
        var face=Instrument.Header(dialog,"Участие в исследовании",840,690);
        dialog.MaxHeight=SystemParameters.WorkArea.Height;
        dialog.WindowStartupLocation=WindowStartupLocation.CenterScreen;
        dialog.ShowInTaskbar=true;
        Instrument.Place(face,panel,22,74,796,594);
        return dialog;
    }
}
