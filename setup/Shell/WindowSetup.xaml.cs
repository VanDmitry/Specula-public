using Specula.Instruments;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Specula.Setup;

public partial class SetupWindow : Window
{
    private enum Page { Welcome, Checking, Ready, ConfirmRemoval, Applying, Result, Retry }
    private readonly ISetup engine;
    private readonly bool removeRequested;
    private bool ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
    private bool canCancel;
    private bool started, removing, operationRu, closeAfterCheck, canceled;
    private Page page;
    private Assessment? assessment;
    private Outcome? result;
    private CancellationTokenSource? active;

    public SetupWindow(ISetup engine, bool removeRequested = false)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        this.removeRequested = removeRequested;
        InitializeComponent();
        Closed += (_,_) => StopMotion();
        var area = SystemParameters.WorkArea;
        if (area.Width > 0 && area.Height > 0)
        {
            MinWidth = Math.Min(MinWidth, area.Width);
            MinHeight = Math.Min(MinHeight, area.Height);
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
        }
        Case.Source = Art.Body;
        Screen.Background = Instruments.Phosphor.Glass;
        MatrixPlane.Background = Instruments.Phosphor.Mesh;
        Heading.OpacityMask = Instruments.Phosphor.LargeMatrix;
        foreach (var label in new FrameworkElement[] { Summary, Notice, Checklist, MoreText, Confirmation,
            Operation, CancelState, Details, RemoveButton, HideInfo })
            label.OpacityMask = Instruments.Phosphor.Matrix;
        Nameplate.Source = Art.Nameplate;
        Icon = Art.Icon;
        CloseArt.Source = Art.Close;
        BuildLabel.Text = Release.Label;
        BuildStamp.Source = MetalStamp.Strike(BuildLabel.Text);
        LanguageButton.Background = new System.Windows.Media.ImageBrush(InitiumOptics.Key("disabled", false)) { Stretch=System.Windows.Media.Stretch.Fill };
        foreach (var b in new[] { ActionButton, ExitButton })
        {
            b.ApplyTemplate();
            foreach (var prop in new[] { Button.IsPressedProperty, IsMouseOverProperty, IsEnabledProperty, IsKeyboardFocusedProperty })
            {
                var descriptor = DependencyPropertyDescriptor.FromProperty(prop, typeof(Button));
                EventHandler update = (_, _) => RefreshKey(b);
                descriptor.AddValueChanged(b, update);
                Closed += (_, _) => descriptor.RemoveValueChanged(b, update);
            }
            b.Loaded += (_, _) => RefreshKey(b);
            RefreshKey(b);
        }
        RenderPage(removeRequested ? Page.Checking : Page.Welcome);
    }

    private string T(string russian, string english) => ru ? russian : english;
    private static Visibility V(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private bool MayRemove => assessment is { CanRemove: true,
        Mode: SetupMode.Installed or SetupMode.Upgrade or SetupMode.Repair };
    // This choice covers setup only. It never grants observation or data sharing.
    private bool updatesAccepted;
    private bool MayApply => updatesAccepted && !removeRequested &&
        assessment?.Mode is SetupMode.Install or SetupMode.Upgrade or SetupMode.Repair;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (started) return;
        started = true;
        if (removeRequested) await Check();
    }

    private async Task Check(bool returnToRemoval = false)
    {
        if (active != null) return;
        using var request = new CancellationTokenSource();
        active = request;
        result = null;
        assessment = null;
        canceled = false;
        removing = false;
        RenderPage(Page.Checking);
        try
        {
            var value = await Task.Run(() => engine.CheckAsync(ru, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            assessment = value;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception)
        {
            // Do not display exception internals, machine configuration or credentials.
        }
        finally { active = null; }
        if (closeAfterCheck) { Close(); return; }
        RenderPage(assessment == null ? Page.Retry :
            (removeRequested || returnToRemoval) && MayRemove ? Page.ConfirmRemoval : Page.Ready);
    }

    private async void ChangeLanguage(object sender, RoutedEventArgs e)
    {
        if (active != null || !started) return;
        ru = !ru;
        // Never repeat an action to translate a completed operation.
        if (page is Page.Result or Page.Retry or Page.Welcome) RenderPage(page);
        else await Check(page == Page.ConfirmRemoval);
    }

    private async void Primary(object sender, RoutedEventArgs e)
    {
        if (!started || active != null || ActionButton.Visibility != Visibility.Visible) return;
        if (!ActionButton.IsEnabled) return;
        if (page == Page.Result && result?.Success == true)
        {
            if (removing || assessment?.Mode != SetupMode.Install || engine is not Engine verified) return;
            ActionButton.IsEnabled = false;
            if (verified.TryOpenVerified()) { Close(); return; }
            InfoPanel.Visibility = Visibility.Collapsed;
            Body.Visibility = Visibility.Visible;
            Summary.Text = T("Не удалось подтвердить запуск. Проверьте установку повторно.", "Start could not be verified. Check the installation again.");
            Announce(Summary);
            return;
        }
        if (page == Page.Welcome && !removeRequested) updatesAccepted=true;
        if (page == Page.Welcome || page == Page.Retry || page == Page.Result && result?.Success != true ||
            page == Page.Ready && assessment is { } known && (known.Mode == SetupMode.Blocked || !Enum.IsDefined(known.Mode)))
        {
            await Check();
            return;
        }
        bool remove = page == Page.ConfirmRemoval;
        if (assessment is not { } current) return;
        if (remove ? !MayRemove || Acknowledge.IsChecked != true : page != Page.Ready || !MayApply)
            return;

        using var request = new CancellationTokenSource();
        active = request;
        removing = remove;
        operationRu = ru;
        canceled = false;
        RenderPage(Page.Applying);
        var progress = new UiProgress(this, request);
        try
        {
            result = await Task.Run(() => engine.ApplyAsync(current.Mode, remove, operationRu,
                progress, request.Token), request.Token);
            canceled = !result.Success && (result.Canceled || request.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception)
        {
            // Only a completed Outcome can assert success, failure details or rollback.
        }
        finally { active = null; }
        RenderPage(Page.Result);
    }

    private sealed class UiProgress(SetupWindow window, CancellationTokenSource owner) : IProgress<Step>
    {
        public void Report(Step value)
        {
            if (window.Dispatcher.HasShutdownStarted) return;
            window.Dispatcher.Invoke(() =>
            {
                if (window.active == owner && window.page == Page.Applying && !owner.IsCancellationRequested)
                    window.ShowProgress(value);
            });
        }
    }

    private void ChooseRemoval(object sender, RoutedEventArgs e)
    {
        if (active == null && page == Page.Ready && MayRemove && !removeRequested)
            RenderPage(Page.ConfirmRemoval);
    }

    private void ConfirmChanged(object sender, RoutedEventArgs e)
    {
        if (page == Page.ConfirmRemoval) ActionButton.IsEnabled = Acknowledge.IsChecked == true && !InfoPanel.IsVisible;
    }

    private async void RequestCancellation()
    {
        if (!canCancel || active is not { IsCancellationRequested: false } request) return;
        ExitButton.IsEnabled = CloseButton.IsEnabled = false;
        ExitButton.Content = T("Отменяем…", "Canceling…");
        CancelState.Text = page == Page.Checking
            ? T("Ожидаем остановки проверки.", "Waiting for the check to stop.")
            : T("Отмена запрошена. Если замена файлов уже началась, дождитесь результата.",
                "Cancellation requested. If file changes have started, wait for the outcome.");
        Announce(CancelState);
        try { await request.CancelAsync(); }
        catch (Exception)
        {
            if (active != request) return;
            CancelState.Text = T("Дождитесь ответа установщика.", "Wait for Setup to respond.");
            Announce(CancelState);
        }
    }

    private void ExitOrBack(object sender, RoutedEventArgs e)
    {
        if (active != null) RequestCancellation();
        else if (page == Page.Ready && !removeRequested) RenderPage(Page.Welcome);
        else if (page == Page.ConfirmRemoval && !removeRequested) RenderPage(Page.Ready);
        else Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (active == null) return;
        e.Cancel = true;
        closeAfterCheck = page == Page.Checking;
        RequestCancellation();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (InfoPanel.IsVisible) MoreClick(sender, e);
        else ExitOrBack(sender, e);
    }

    private static void Announce(TextBlock text)
    {
        if (text.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    private void MoreClick(object sender, RoutedEventArgs e)
    {
        bool open = InfoPanel.Visibility != Visibility.Visible;
        InfoPanel.Visibility = V(open);
        DisplayContent.VerticalAlignment = open ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        Body.Visibility = V(!open);
        if (page == Page.ConfirmRemoval) ActionButton.IsEnabled = !open && Acknowledge.IsChecked == true;
        if (open) { Details.ScrollToHome(); HideInfo.Focus(); }
        else More.Focus();
    }

    private void RefreshKey(Button b)
    {
        if (b.Template?.FindName("KeyArt", b) is Image key)
        {
            string style = !b.IsEnabled ? "disabled" : b.IsPressed ? "pressed" : b.IsMouseOver ? "hover" : "normal";
            var layers = new System.Windows.Media.DrawingGroup();
            using (var dc = layers.Open())
                KeyGeometry.Draw(dc, InitiumOptics.Key(style,b.IsKeyboardFocused,b == ExitButton), new Size(b.Width,b.Height));
            var face = new System.Windows.Media.DrawingImage(layers);
            face.Freeze();
            key.Source = face;
        }
    }

    readonly Lazy<Aperture> optics = new(() => new Aperture());
    internal Aperture Mechanism => optics.Value;
    internal bool SampleManually { get; set; }
    internal bool InMotion { get; private set; }
    double from, target;
    bool positioned, forwardComplete;
    long received;
    string actionHeading = "";

    void StopMotion()
    {
        if (InMotion) System.Windows.Media.CompositionTarget.Rendering -= Animate;
        InMotion = false;
    }

    void Animate(object? sender, EventArgs e) =>
        SampleMotion(System.Diagnostics.Stopwatch.GetElapsedTime(received).TotalMilliseconds);

    internal void SampleMotion(double milliseconds)
    {
        if (!InMotion) return;
        double t = Math.Clamp(milliseconds / 100, 0, 1);
        Iris.Source = Mechanism.Draw(t == 1 ? target : from + (target-from)*t);
        if (t == 1) StopMotion();
    }

    void MoveTo(double fraction)
    {
        if (positioned && fraction == target) return;
        // A whole burst may arrive before the first composition pass. A
        // change of direction then supersedes the pending pose immediately.
        bool overtaken = InMotion && (target-from)*(fraction-target)<0;
        StopMotion();
        from = Mechanism.Fraction;
        target = fraction;
        if (!positioned || overtaken || target==from)
        {
            positioned = true;
            Iris.Source = Mechanism.Draw(target);
            return;
        }
        received = System.Diagnostics.Stopwatch.GetTimestamp();
        InMotion = true;
        if (!SampleManually) System.Windows.Media.CompositionTarget.Rendering += Animate;
    }

    private void ShowProgress(Step step)
    {
        if (!step.CanCancel && canCancel)
        {
            canCancel = false;
            ExitButton.IsEnabled = CloseButton.IsEnabled = false;
            CancelState.Text = T("Дождитесь завершения или отката.", "Wait for completion or rollback.");
            Announce(CancelState);
        }
        bool known = step.Phase is (SetupPhase.Executing or SetupPhase.Verifying) && step.Fraction is >= 0 and <= 1 && step.Percent is >= 0 and <= 100;
        // MSI can reset its estimate even after completing a forward range.
        // A reverse range starts at 100% and is not itself a completion.
        if (step.Phase == SetupPhase.RollingBack) forwardComplete = false;
        if (known && !step.Reverse && step.Fraction == 1) forwardComplete = true;
        bool finishing = forwardComplete && (!known || step.Fraction != 1 || step.Reverse);
        if (finishing) known = false;
        Meter.Visibility = V(known);
        Unknown.Visibility = V(!known);
        Heading.Text = step.Phase switch
        {
            SetupPhase.RollingBack => T("Откат", "Rollback"),
            SetupPhase.Verifying => T("Проверка результата", "Verification"),
            _ when finishing => actionHeading,
            SetupPhase.Preparing => T("Подготовка", "Preparing"),
            _ => actionHeading
        };
        if (known)
        {
            Meter.Value = step.Fraction!.Value;
            MoveTo(Meter.Value);
        }
        else
        {
            StopMotion();
            if (step.Phase == SetupPhase.Verifying || finishing)
                Iris.Source = Mechanism.Draw(1);
            else
            {
                Meter.Value = 0;
                positioned = false;
                Iris.Source = InitiumOptics.Lamp("cyan",3);
            }
        }
        Operation.Text = !known && (finishing || step.Phase == SetupPhase.Verifying) ? T("Ожидаем подтверждения", "Awaiting confirmation") :
            known ? $"{step.Text}  {step.Percent}%" : step.Text;
        Announce(Operation);
    }

    private void RenderPage(Page next)
    {
        StopMotion();
        positioned = forwardComplete = false;
        page = next;
        Language = XmlLanguage.GetLanguage(ru ? "ru-RU" : "en-US");
        Title = "SPECULA INITIUM";
        LanguageButton.Content = ru ? "_EN" : "_RU";
        AutomationProperties.SetName(LanguageButton, ru ? "Switch to English" : "Перейти на русский");
        LanguageButton.IsEnabled = active == null;
        AutomationProperties.SetName(CloseButton, T("Закрыть", "Close"));
        bool busy = next is Page.Checking or Page.Applying;
        bool confirm = next == Page.ConfirmRemoval;
        bool ready = next == Page.Ready;
        bool blocked = assessment is { } info && (info.Mode == SetupMode.Blocked || !Enum.IsDefined(info.Mode));
        bool completed = next == Page.Result;
        bool success = completed && result?.Success == true;
        bool failed = next == Page.Retry || completed && !success || blocked;
        bool fresh = ready && assessment?.Mode == SetupMode.Install && !removeRequested;
        canCancel = busy;
        InfoPanel.Visibility = Visibility.Collapsed;
        Body.Visibility = Visibility.Visible;
        ActionButton.Content = null;
        ActionButton.IsEnabled = !confirm;
        RemoveButton.Content = T("_Удалить…", "Unin_stall…");
        RemoveButton.Visibility = V(ready && MayRemove && !removeRequested);
        ExitButton.IsEnabled = CloseButton.IsEnabled = true;
        ExitButton.Visibility = Visibility.Visible;
        ExitButton.Content = busy ? T("_Отмена", "_Cancel") :
            (confirm || ready) && !removeRequested ? T("_Назад", "_Back") : T("_Закрыть", "_Close");
        Acknowledge.IsChecked = false;
        Acknowledge.Visibility = V(confirm);
        Confirmation.Text = T("Подтверждаю удаление SPECULA.", "I confirm removal of SPECULA.");
        AutomationProperties.SetName(Acknowledge, Confirmation.Text);
        MoreText.Text = T("Подробнее", "Details");
        HideInfo.Content = T("Скрыть", "Hide");
        Details.Text = ready || confirm ? string.Join(Environment.NewLine,
            new[] { assessment!.Summary, assessment.Details, assessment.Destination, assessment.Version }
                .Where(x => !string.IsNullOrWhiteSpace(x))) : completed ?
            string.Join(Environment.NewLine, result?.Message, result?.LogPath).Trim() : "";
        More.Visibility = V(Details.Text.Length > 0);
        Details.Text += Environment.NewLine + Release.Identity;
        AutomationProperties.SetName(More, MoreText.Text);
        AutomationProperties.SetName(Details, MoreText.Text);
        Checks.Visibility = V(fresh);
        Checklist.Text = T("Windows 11 x64\nМесто на диске\nПрава пользователя", "Windows 11 x64\nDisk space\nUser permissions");
        Rule.Visibility = V(next == Page.Welcome);
        Operation.Visibility = CancelState.Visibility = V(busy);
        Operation.Text = CancelState.Text = "";
        Meter.Visibility = Visibility.Collapsed;
        Unknown.Visibility = V(busy);
        AutomationProperties.SetName(Unknown, T("Ход операции пока неизвестен", "Progress not yet available"));
        Summary.Text = Notice.Text = "";
        Summary.FontSize = next == Page.Welcome ? 20 : completed || confirm ? 16 : 18;
        Summary.LineHeight = completed ? 18 : double.NaN;
        Summary.LineStackingStrategy = completed ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight;
        DisplayContent.VerticalAlignment = VerticalAlignment.Center;
        Label1.Text = T("Проверка", "Check");
        Label2.Text = removing || confirm ? T("Удаление", "Remove") : T("Установка", "Install");
        Label3.Text = T("Готово", "Done");
        var cyan = Meter.Foreground;
        var gray = System.Windows.Media.Brushes.Silver;
        bool applied = next == Page.Applying || completed;
        Wire1.Fill = applied ? cyan : gray;
        Wire2.Fill = success ? cyan : gray;
        var red = System.Windows.Media.Brushes.Salmon;
        bool checkOk = ready && !blocked || confirm || applied;
        S1.Text = next == Page.Welcome ? "" : checkOk ? "✓" : failed ? canceled ? "–" : "×" : "•";
        S2.Text = success ? "✓" : completed ? canceled ? "–" : "×" : applied ? "•" : "";
        S3.Text = success ? "✓" : "";
        S1.Foreground = next == Page.Welcome ? gray : checkOk || !failed ? cyan : canceled ? gray : red;
        S2.Foreground = completed && !success ? canceled ? gray : red : applied ? cyan : gray;
        S3.Foreground = success ? cyan : gray;
        string light = next == Page.Welcome ? "amber" : success ? "lime" :
            failed ? canceled ? "stopped" : "error" : "cyan";
        Iris.Source = InitiumOptics.Lamp(light, success ? 6 : 3);
        AutomationProperties.SetName(Iris, T("Индикатор этапа", "Stage indicator"));
        string retry = T("_Повторить", "_Check again");
        switch (next)
        {
            case Page.Welcome:
                updatesAccepted=false;
                Heading.Text = T("Условия установки", "Setup terms");
                Summary.Text = T("Автообновления обязательны.", "Automatic updates are required.");
                Notice.Text = T("В тестовой сборке они отключены. Участие и отправка данных требуют отдельных согласий.",
                    "This test build has updates disabled. Participation and data sharing require separate consent.");
                ActionButton.Content = T("_Принять и продолжить", "_Accept and continue");
                ExitButton.Content = T("_Отказаться", "_Decline");
                break;
            case Page.Checking:
                Heading.Text = T("Проверка", "Checking");
                Operation.Text = T("Проверяем компьютер и пакет", "Checking the computer and package");
                break;
            case Page.Ready:
                if (blocked || removeRequested || assessment!.Mode == SetupMode.Installed)
                {
                    Heading.Text = blocked ? T("Проверка не пройдена", "Check failed") :
                        removeRequested ? T("Удаление недоступно", "Removal unavailable") : T("SPECULA установлена", "SPECULA installed");
                    Summary.Text = assessment!.Summary;
                    if (blocked) ActionButton.Content = retry;
                }
                else
                {
                    Heading.Text = fresh ? T("Готово к установке", "Ready to install") :
                        assessment.Mode == SetupMode.Upgrade ? T("Готово к обновлению", "Ready to update") :
                            T("Восстановление", "Repair");
                    if (!fresh) Summary.Text = T("История, настройки и UUID узла сохранятся.",
                        "History, settings and the node ID will be kept.");
                    ActionButton.Content = fresh ? T("_Установить", "_Install") :
                        assessment.Mode == SetupMode.Upgrade ? T("_Обновить", "_Update") : T("_Восстановить", "_Repair");
                }
                break;
            case Page.ConfirmRemoval:
                Heading.Text = T("Удалить SPECULA?", "Uninstall SPECULA?");
                Summary.Text = T("История, настройки и UUID останутся.",
                    "History, settings and ID will remain.");
                ActionButton.Content = T("_Удалить", "_Uninstall");
                break;
            case Page.Applying:
                Heading.Text = removing ? T("Удаление", "Uninstalling") : assessment!.Mode switch
                {
                    SetupMode.Upgrade => T("Обновление", "Updating"),
                    SetupMode.Repair => T("Восстановление", "Repairing"),
                    _ => T("Установка", "Installation")
                };
                actionHeading = Heading.Text;
                Heading.Text = T("Подготовка", "Preparing");
                Meter.Value = 0;
                Operation.Text = removing ? T("Подготовка к удалению", "Preparing to uninstall") :
                    T("Подготовка к установке", "Preparing to install");
                break;
            case Page.Retry:
                Heading.Text = canceled ? T("Проверка отменена", "Check canceled") : T("Ошибка проверки", "Check failed");
                Summary.Text = T("Повторите проверку или закройте окно.", "Check again or close the window.");
                ActionButton.Content = retry;
                break;
            case Page.Result:
                Heading.Text = success ? removing ? T("Программа удалена", "Application uninstalled")
                    : assessment!.Mode switch
                    {
                        SetupMode.Install => T("SPECULA установлена", "SPECULA installed"),
                        SetupMode.Upgrade => T("SPECULA обновлена", "SPECULA updated"),
                        _ => T("SPECULA восстановлена", "SPECULA repaired")
                    } : canceled ? T("Операция отменена", "Operation canceled") : T("Ошибка установки", "Setup failed");
                if (success)
                {
                    Meter.Value = 1;
                    Meter.Visibility = Visibility.Visible;
                    Operation.Text = "100%";
                    Operation.Visibility = Visibility.Visible;
                    bool open = !removing && assessment!.Mode == SetupMode.Install;
                    Summary.Text = open ? T("Можно начать наблюдение", "Ready to start observing") :
                        T("История и настройки сохранены.", "History and settings kept.");
                    if (open) ActionButton.Content = T("_Открыть SPECULA", "_Open SPECULA");
                }
                else
                {
                    Summary.Text = !string.IsNullOrEmpty(result?.Message) ?
                        (operationRu == ru ? "" : operationRu ? "[RU] " : "[EN] ") + result.Message :
                        T("Проверьте состояние программы перед повторной попыткой.", "Check the installation before trying again.");
                    ActionButton.Content = retry;
                }
                break;
        }
        AutomationProperties.SetName(Meter, Heading.Text);
        Summary.Visibility = V(Summary.Text.Length != 0);
        Notice.Visibility = V(Notice.Text.Length != 0);
        ActionButton.Visibility = V(ActionButton.Content != null);
        ReadoutRow.HorizontalAlignment = Checks.Visibility == Visibility.Visible || Operation.Visibility == Visibility.Visible
            ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        ExitButton.Margin = new Thickness(0,0,ActionButton.Content == null ? 0 : 6,0);
        Body.ScrollToTop();
        if (IsVisible) Heading.Focus();
        Announce(Summary);
    }
}
