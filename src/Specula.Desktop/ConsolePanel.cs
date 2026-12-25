using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Specula.UiLab;
using Specula.Instruments;
using static Specula.Desktop.Instrument;

namespace Specula.Desktop;

internal sealed record ObservationView(string State,string Last,string Detail,bool Start,bool Pause,bool Stop,
    string StartName="Начать",bool Active=false,string Schedule="До пробы",string Seconds="—",
    ObservationParameters? Profile=null,DateTimeOffset? Completed=null)
{
    internal string ProfileName=>Profile switch {
        {Linked:true,ConfigVersion:>0} p=>$"Профиль центра v{p.ConfigVersion}",
        {Linked:true}=>"Локальный · обмен",
        null=>"Нет снимка профиля",
        _=>"Локальный профиль"
    };
    internal static ObservationView Read(RuntimeState home,Display view,bool busy,DateTimeOffset now)
    {
        var node=home.Identity?.NodeId??Guid.Empty;
        // Never fall back to an older checkpoint to display the live schedule.
        var checkpoint=Checkpoint.Head<CollectorState>(Path.Combine(home.JournalPath,"state","collector.json"));
        if(checkpoint?.NodeId!=node || checkpoint.CollectionSessionId==Guid.Empty)checkpoint=null;
        return Resolve(view,busy,RuntimeState.Permitted(home.Consent,node,now),checkpoint,TimeProvider.System);
    }

    internal static ObservationView Resolve(Display view,bool busy,bool consent,CollectorState? checkpoint,TimeProvider clock)
    {
        string last=checkpoint?.RoundCompletedUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")??"—";
        bool run=view.Mode=="running",paused=view.Mode=="paused";
        bool ready=consent && !run && !busy && view.CanToggle;
        string detail=view.Text.Replace("SPECULA · ","");
        bool active=consent && run && busy && view.Color==Iris.Running && checkpoint?.RoundCompletedUtc!=null;
        bool starting=busy && checkpoint is {RoundCompletedUtc:null} &&
            clock.GetUtcNow()-checkpoint.StartedAtUtc < ObservationParameters.PulseLifetime;
        string phase=!consent?"ОЖИДАЕТ СОГЛАСИЯ":!run && busy?"ОСТАНОВКА":paused?"НА ПАУЗЕ":
            !run?"ОСТАНОВЛЕНО":view.Color==Iris.Fault?"ОШИБКА СБОРА":view.Color==Iris.Paused?"НУЖНА СВЯЗЬ":
            active?"АКТИВНО":starting?"ЗАПУСК":"НЕТ СВЯЗИ С CORE";
        string plan="До пробы",digits="—";
        if((active||starting && run && consent && view.Color==Iris.Unknown) && checkpoint?.RoundStartedUtc!=null)plan="Измерение…";
        else if(active && checkpoint is {ControlOrigin:long origin,Parameters:{} p,NextControlUtc:{} next,RoundCompletedUtc:{} at}
            && next-at==p.Control && origin>=0 && origin<=clock.GetTimestamp())
        {
            double remaining=(p.Control-clock.GetElapsedTime(origin)).TotalSeconds;
            if(remaining>0) digits=Math.Ceiling(remaining).ToString("000",System.Globalization.CultureInfo.InvariantCulture);
            else plan="Ожидание запуска";
        }
        else if(active)plan="Нет расписания";
        return new(phase,last,detail,ready,run && consent && view.CanToggle,consent && (run||paused),
            paused?"Возобновить":"Начать",active,plan,digits,checkpoint?.Parameters,
            checkpoint?.RoundStartedUtc==null ? checkpoint?.RoundCompletedUtc : null);
    }
}

public partial class MainWindow
{
    internal ObservationView Current {get;private set;}=new("ЗАПУСК","—","Ожидание Core",false,false,false);
    internal event Action? ReadingChanged;
    string liveJournal="";
    bool external;
    internal Button History {get;private set;}=null!;
    internal void UpdateIndicators()
    {
        var board=Precision.Board;
        bool past=external||board.InHistory;
        History.IsEnabled=external||board.State.Last>0;
        History.Content=past?"К ТЕКУЩИМ":"ИСТОРИЯ";
        ((GlassKey)History).Bright=past;
        string action=past?"Вернуться к текущим данным":History.IsEnabled?"История · к первому раунду":"Для истории нужны два раунда";
        History.ToolTip=action;
        System.Windows.Automation.AutomationProperties.SetName(History,action);
        if(!_historyOnly) Present(Current);
        ReadingChanged?.Invoke();
    }

    internal void Present(ObservationView v)
    {
        var coverage=v.Active && !external && v.Profile!=null
            ? Precision.Board.State.Coverage(v.Profile,v.Completed) : "—";
        Precision.Board.ShowObservation(v.State,v.Last,v.Schedule,v.Seconds,v.Active,
            v.ProfileName,"Узел "+Environment.MachineName,v.Detail,coverage);
    }

    private void ReadClock()
    {
        if(_monitor==null||!Precision.Board.Live||_exiting)return;
        try{
            var home=RuntimeState.Local;
            var time=DateTimeOffset.UtcNow;
            var view=ObservationControl.Read(home,time);
            _mode=view.Mode;
            Current=ObservationView.Read(home,view,_monitor.Active,time);
        }catch(Exception){ Current=new("ОШИБКА СБОРА","—","Проверьте параметры",false,false,false); }
        Present(Current);
        ReadingChanged?.Invoke();
    }

    private UIElement Assemble()
    {
        var root=new DockPanel();
        var bar=new PanelFace("header"){Height=91,MaxWidth=1680,ClipToBounds=true};
        DockPanel.SetDock(bar,Dock.Top);root.Children.Add(bar);
        var grip=bar.Place(new Border{Background=Brushes.Transparent},8,6,400,68);
        Chrome(this,grip);
        WindowChrome.SetWindowChrome(this,new WindowChrome{CaptionHeight=0,ResizeBorderThickness=new Thickness(6),
            CornerRadius=Instrument.RimClip(),GlassFrameThickness=new Thickness(0),UseAeroCaptionButtons=false});
        var badge=bar.Place(new Image{Source=Files.Image("brand-nameplate"),IsHitTestVisible=false},30,10,650,62);
        Border Seam()=>bar.Place(new Border{Background=Ink("#938471"),IsHitTestVisible=false},0,23,1,47);
        var nameSeam=Seam();var keySeam=Seam();
        var seal=bar.Place(new StackPanel{IsHitTestVisible=false},680,14,195,56);
        foreach(var label in new[]{"v"+Instrument.Version,"Сборка "+Instrument.Date}){
            var die=Setup.MetalStamp.Strike(label, stacked:true);
            int width=(10+label.Length*9)*die.PixelWidth/260;
            seal.Children.Add(new Image{
                Source=new System.Windows.Media.Imaging.CroppedBitmap(die,new Int32Rect((die.PixelWidth-width)/2,0,width,die.PixelHeight)),
                Height=25,HorizontalAlignment=HorizontalAlignment.Left});
        }
        grip.ToolTip=$"SPECULA {Instrument.Version} · {Instrument.Date} МСК · перетащите для перемещения окна";
        var board=Precision.Board;
        board.State.Archive=_historyOnly;
        var control=bar.Place(Key(_historyOnly?"ЖУРНАЛЫ":"УПРАВЛЕНИЕ",Tools,false,_historyOnly?"Открыть журнал · F2":"Управление · F2"),0,12,164,KeyGeometry.Height);
        var parameters=bar.Place(Key("ПАРАМЕТРЫ",ShowParameters,false,"Параметры · F3"),0,12,164,KeyGeometry.Height);
        History=bar.Place(Key("ИСТОРИЯ",()=>{
            if(external||board.InHistory){ReturnToPresent();return;}
            board.SetAuto(false);board.At(0);
        }),0,12,164,KeyGeometry.Height);
        var mini=bar.Place(Key("−",()=>WindowState=WindowState.Minimized,false,"Свернуть"),0,12,KeyGeometry.UtilityWidth,KeyGeometry.Height);
        var max=bar.Place(Key("□",()=>WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized,
            false,"Развернуть или восстановить"),0,12,KeyGeometry.UtilityWidth,KeyGeometry.Height);
        var exit=bar.Place(Key("×",Close,false,_historyOnly?"Закрыть":"Закрыть окно · сбор продолжится"),0,12,KeyGeometry.UtilityWidth,KeyGeometry.Height);
        foreach(var button in new[]{control,parameters,History})button.FontSize=17;
        foreach(var button in new[]{mini,max,exit})button.FontSize=23;
        void Move(FrameworkElement el,double x,double y,double w){Canvas.SetLeft(el,x);Canvas.SetTop(el,y);el.Width=w;}
        bar.SizeChanged+=(_,_)=>{
            double w=bar.ActualWidth;if(w<550)return;
            bool small=w<1140;
            bar.Height=small?154:91;
            // Measured from the inner lip (21) to the lower edge of the strip (94).
            double center=small ? 50 : 57;
            grip.Width=w-198;grip.Height=bar.Height-10;
            double keyWidth=small?Math.Min(182,Math.Floor((w-42)/3)):Math.Clamp(Math.Floor(w*.125),160,178);
            double utilityLeft=w-20-3*KeyGeometry.UtilityWidth-4;
            double edge=small?Math.Floor((w+3*keyWidth)/2):utilityLeft-16;
            double start=edge-3*keyWidth;
            double stampRight=small?utilityLeft-8:start;
            double sealScale=Math.Clamp((stampRight-60)/370,.55,1);
            double stampLeft=stampRight-196*sealScale;
            seal.RenderTransform=new ScaleTransform(sealScale,sealScale);
            Move(badge,38,center-31,stampLeft-74);
            Move(nameSeam,stampLeft-16,center-23.5,1);
            Move(keySeam,utilityLeft-8,center-23.5,1);
            Move(seal,stampLeft,center-25*sealScale,191);
            Move(control,start,small?84:center-KeyGeometry.Height/2,keyWidth);
            Move(parameters,start+keyWidth,small?84:center-KeyGeometry.Height/2,keyWidth);
            Move(History,start+2*keyWidth,small?84:center-KeyGeometry.Height/2,keyWidth);
            int slot=0;
            foreach(var button in new[]{mini,max,exit})
                Move(button,utilityLeft+slot++*(KeyGeometry.UtilityWidth+2),center-KeyGeometry.Height/2,KeyGeometry.UtilityWidth);
        };
        StateChanged+=(_,_)=>{
            root.Margin=WindowState==WindowState.Maximized?new Thickness(SystemParameters.WindowResizeBorderThickness.Left+4):new Thickness(0);
            max.Content=WindowState==WindowState.Maximized?"❐":"□";
        };
        board.ViewChanged+=UpdateIndicators;
        root.Children.Add(Precision);
        UpdateIndicators();
        return root;
    }

    private void Archive()
    {
        var choose=new Microsoft.Win32.OpenFolderDialog{Title="SPECULA · Локальный архив наблюдений для чтения"};
        if(choose.ShowDialog(this)!=true)return;
        if(new Uri(choose.FolderName).IsUnc || new DriveInfo(Path.GetPathRoot(choose.FolderName)!).DriveType!=DriveType.Fixed){
            Notice.Show(this,"Выберите локальный каталог на этом компьютере.");return;
        }
        external=true;Precision.Board.State.Archive=true;Precision.ChangeSource(choose.FolderName);UpdateIndicators();
    }

    private void ReturnToPresent()
    {
        if(external){external=false;Precision.Board.State.Archive=_historyOnly;Precision.ChangeSource(liveJournal);}
        Precision.Board.SetAuto(false);Precision.Board.At(Precision.Board.State.Last);
        UpdateIndicators();
    }

    void About()
    {
        string id=_historyOnly?"Просмотр без подключения к узлу":RuntimeState.Local.Identity?.NodeId.ToString()??"Нет регистрации";
        Notice.Show(this,$"SPECULA Precision {Instrument.Version} · {Instrument.Date} МСК\n"+
            $"Core {typeof(Observation).Assembly.GetName().Version!.ToString(3)} · Precision {typeof(PrecisionPanel).Assembly.GetName().Version!.ToString(3)}\n"+
            $"Узел · {id}\n\nТумблер АВТО / РУЧН управляет воспроизведением журнала. Клавиши ← и → выбирают раунд. Кнопка «К текущим» возвращает к свежим данным.\n"+
            "Крестик скрывает прибор. Выход из интерфейса в трее оставляет сбор включённым.","О приборе");
    }

    internal Window Management(ObservationView? review=null)
    {
        var dialog=new Window {Owner=this};
        var face=Header(dialog,"Управление наблюдением");
        face.Place(new PanelFace(),22,74,936,213);
        face.Place(new PanelFace("crt"),39,91,383,179);
        var status=face.Place(Text("",30,"#FFC449",true),73,118,316,78);
        status.FontStyle=FontStyles.Italic;
        face.Place(new Border{Background=Ink("#48896A")},73,199,311,1);
        var last=face.Place(Text("",18,"#98FFBF",true),73,210,311,30);
        var begin=face.Place(Key("Начать",Toggle,true),430,109,172,KeyGeometry.Height);
        var pause=face.Place(Key("Пауза",Toggle),602,109,172,KeyGeometry.Height);
        var stop=face.Place(Key("Остановить",()=>{
            try{
            if(Confirm("Остановить наблюдение? Участие и история сохранятся. Для запуска выберите «Начать».") &&
                RuntimeState.Local.Mode is "running" or "paused"){
                RuntimeState.Local.SetMode("stopped");Pulse();
            }
            }catch(Exception){Notice.Show(dialog,"Не удалось подтвердить остановку. Проверьте наблюдение.");}
        }),774,109,172,KeyGeometry.Height);
        face.Place(LogonCheck,445,194,491,31);
        face.Place(LogonNote,486,227,448,42);
        void Refresh(){
            var now=review??Current;
            status.Text="НАБЛЮДЕНИЕ\n"+now.State;
            status.FontSize=now.State.Length>14?24:30;
            status.Foreground=Ink(now.Active?"#85FFBD":"#FFBD45");
            last.Text="Последний раунд  "+(now.Last.Length>=8?now.Last[^8..]:now.Last);
            last.ToolTip=now.Last+" · "+now.Detail;status.ToolTip=now.Detail;
            begin.Content=now.StartName.ToUpperInvariant();begin.IsEnabled=now.Start;
            System.Windows.Automation.AutomationProperties.SetName(begin,now.StartName);
            pause.IsEnabled=now.Pause;stop.IsEnabled=now.Stop;
            ((GlassKey)pause).Bright=now.Pause;
        }
        foreach(double left in new[]{22d,496d}){
            face.Place(new PanelFace(),left,299,462,323);
            face.Place(Text(left==22?"НАСТРОЙКИ И СВЯЗЬ":"СОБЫТИЯ И УЧАСТИЕ",19),left+32,315,249,30);
            face.Place(new Border{Background=Ink("#887561")},left+273,328,160,1);
        }
        void Command(string caption,Action run,int column,int row,string? tip=null){
            var key=face.Place(Key(caption,()=>{dialog.Close();run();},false,tip),43+474*column,344+67*row,420,KeyGeometry.Height);
            key.FontSize=22;
            if(column==1 && row==2)((GlassKey)key).Caution=true;
        }
        Command("Параметры наблюдения",ShowParameters,0,0);
        Command("Диагностика DNS",DnsChoice,0,1,"Решение о диагностике DNS для текущего профиля");
        Command("Обмен с центром в LAN…",()=>Enrollment.Open(this,RuntimeState.Local),0,2);
        Command("Связь с центром…",()=>ContactQuestion(true),0,3,"Связь с центром и возобновление обмена");
        Command("Отметить обрыв",()=>Mark("interruption_noticed"),1,0,"Отметить замеченный обрыв");
        Command("Отметить восстановление",()=>Mark("recovery_noticed"),1,1,"Отметить восстановление связи");
        Command("Прекратить участие…",()=>Finish(true),1,2,"Прекратить участие и сохранить историю");
        Footer(face,dialog);
        ReadingChanged+=Refresh;Refresh();
        dialog.Closed+=(_,_)=>{ReadingChanged-=Refresh;face.Children.Remove(LogonCheck);face.Children.Remove(LogonNote);};
        return dialog;
    }
}
