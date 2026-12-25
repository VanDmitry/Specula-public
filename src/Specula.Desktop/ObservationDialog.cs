using System;
using Specula.Instruments;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Specula.UiLab;
using static Specula.Desktop.Instrument;

namespace Specula.Desktop;

internal sealed class ObservationDialog : Window
{
    internal IReadOnlyList<ParameterRow> Rows {get;private set;}=[];
    internal readonly StackPanel Lines=new();
    readonly Button[] sections=new Button[4];
    readonly ScrollViewer scroll;
    readonly TextBlock source,stamp;
    readonly ObservationParameters? snapshot;
    readonly DateTimeOffset? sample;
    readonly bool historyOnly,past;
    readonly string[]? readings;
    Button? options,context;
    int page;
    bool effective;
    internal ObservationDialog(ObservationParameters? parameters,bool historyOnly,DateTimeOffset? sample=null,
        bool past=false,Action? configure=null,Action? archive=null,Action? about=null,Model? model=null)
    {
        this.historyOnly=historyOnly;this.past=past;this.sample=sample;
        snapshot=historyOnly?null:parameters;
        if(model is { Empty:false })
            readings=Enumerable.Range(0,Model.Names.Length).Select(i=>{
                var result=model.Read(i).Display;
                return result.State==ReadingState.Disabled && i>=4 ? "Нет в этой сборке"
                    : model.Caption(i)+" · "+result.Detail;
            }).ToArray();
        var face=Header(this,"Параметры наблюдения");
        face.Place(new PanelFace(),22,74,936,94);
        face.Place(new PanelFace("crt"),39,91,697,60);
        face.Place(Text("ИСТОЧНИК ДАННЫХ",16,"#8AFFAF",true),59,96,395,23).FontStyle=FontStyles.Italic;
        source=face.Place(Text("",18,"#9DFFBD",true),59,119,410,26);
        stamp=face.Place(Text("",19,"#9DFFBD",true),475,109,242,29);
        face.Place(Text("Только просмотр",17,"#DCCFBE"),762,108,179,31);
        face.Place(new PanelFace(),22,180,216,442);
        face.Place(new PanelFace("crt"),246,180,712,442);
        string[] labels=["КАНАЛЫ","ДИАГНОСТИКА","ЖУРНАЛ","PRECISION"];
        for(int i=0;i<4;i++){
            int index=i;
            sections[i]=face.Place(Key(labels[i],()=>Select(index)),39,219+99*i,182,KeyGeometry.Height);
            sections[i].FontSize=18;
        }
        face.Place(Text("ПАРАМЕТР",20,"#92FFC1",true),291,217,300,32);
        face.Place(Text("ЗНАЧЕНИЕ",20,"#92FFC1",true),597,217,290,32);
        face.Place(new Border{Background=Ink("#74D8A7")},286,250,610,1);
        scroll=face.Place(Scroll(Lines),284,253,630,308);
        Footer(face,this);
        if(!historyOnly && configure!=null){
            var toggle=face.Place(Key("Действующий профиль"),38,638,KeyGeometry.FooterWidth,KeyGeometry.Height);
            toggle.Click+=(_,_)=>{
                effective=!effective;LoadSource();
                toggle.Content=effective?"Показанный сеанс":"Действующий профиль";
            };
            options=face.Place(Key("Настроить каналы",()=>{Close();configure();}),327,638,KeyGeometry.FooterWidth,KeyGeometry.Height);
        }
        if(archive!=null||about!=null)context=face.Place(Key("",()=>{
            Close();if(page==2)archive?.Invoke();else about?.Invoke();
        }),327,638,KeyGeometry.FooterWidth,KeyGeometry.Height);
        LoadSource();
    }

    private void LoadSource()
    {
        ObservationParameters? profile=snapshot;
        ObservationParameters? local=null;
        string time=sample?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")??"—";
        string label=historyOnly||past?"Выбранный исторический раунд":"Последний показанный сеанс";
        if(effective){
            try {
                var home=RuntimeState.Local;
                var settings=RuntimeState.ReadConfig(home.Config);
                local=ObservationParameters.For(settings);
                var link=Delivery.Participation.Load(home);
                profile=local;
                if(link?.HasConsent(home)==true){
                    var policy=new Delivery.PolicyFile(home,link.Node);
                    var applied=policy.Current();
                    profile=ObservationParameters.For(policy.Effective(settings)) with {
                        Linked=true,ConfigVersion=applied?.Policy.Version??0,UploadHours=applied?.Policy.UploadHours??12};
                }
                label=home.Mode=="running" ? "Действующий профиль" : "Профиль при возобновлении";
                time=""; // a configuration is not a measurement
            }catch(Exception){profile=null;label="Профиль недоступен";time="—";}
        }
        source.Text=label;stamp.Text=time;
        var rows=ParameterTable.Rows(profile).ToList();
        if(profile!=null){
            rows[0]=new("Каналы","Windows","По профилю");
            rows.Insert(1,new("Каналы","Период после раунда",$"{profile.Control.TotalSeconds:0.##} с"));
            rows.Insert(2,new("Каналы","Тайм-аут Windows",$"{profile.ProbeTimeout.TotalSeconds:0.##} с"));
            rows.Add(new("Каналы","Режим измерений",profile.Mode.ToString()));
            rows.Insert(0,new("Каналы","Источник настроек",profile.ConfigVersion>0
                ? $"Центр · версия {profile.ConfigVersion}" : "Локальный профиль"));
            rows.Insert(1,new("Каналы","Обмен с центром",profile.Linked?"Настроен":"Не настроен"));
            rows.Insert(2,new("Каналы","Каналы на панели","Включены / всего. DNS входит в Windows."));
            if(effective && local!=null){
                rows.RemoveAll(r=>r.Section=="Каналы" && r.Name is "Прямой HTTPS" or "HTTPS рабочего пути" or "SSH" or "Windows" or "Новый AWG" or "Новый Xray");
                for(int i=0;i<Model.Names.Length;i++)
                    rows.Insert(3+i,new("Каналы",Model.Names[i],(i==4 && profile.Awg || i==5 && profile.Xray)
                        ? $"По профилю, интервал от {profile.FreshInterval.TotalSeconds:0} с"
                        : Model.Included(profile,i) ? "Включён"
                        : Model.Included(local,i) ? "Выключен политикой центра" : "Не настроен на узле"));
            }
            for(int i=0;i<rows.Count;i++){
                var row=rows[i];
                if(row.Section=="Каналы" && row.Value=="Отключено в профиле" && row.Name!="DNS внутри пробы Windows")
                    rows[i]=row with {Value="Не настроено в профиле"};
                if(effective && row.Name=="Шкала времени")rows[i]=row with {Value="По действующей конфигурации"};
            }
        }
        if(!effective && readings!=null)
            for(int i=0;i<readings.Length;i++)
                rows.Insert(i,new("Каналы",Model.Names[i]+" · раунд",readings[i]));
        Rows=rows;
        Select(page);
    }
    internal void Select(int selected)
    {
        page=selected;
        if(options!=null)options.Visibility=page==0?Visibility.Visible:Visibility.Collapsed;
        if(context!=null){
            context.Visibility=page is 2 or 3?Visibility.Visible:Visibility.Collapsed;
            context.Content=context.ToolTip=page==2?"Открыть архив…":"О приборе";
            System.Windows.Automation.AutomationProperties.SetName(context,(string)context.Content);
        }
        for(int i=0;i<sections.Length;i++)((GlassKey)sections[i]).Bright=i==selected;
        Lines.Children.Clear();
        foreach(var row in Rows.Where(r=>(r.Section switch {"Каналы"=>0,"Диагностика"=>1,"Журнал"=>2,_=>3})==page)){
            var line=new Grid{MinHeight=43};
            line.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(308)});
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var name=Text(row.Name,17,"#A0FFBD",true);name.Margin=new Thickness(7,8,13,7);
            var value=Text(row.Value,17,"#A0FFBD",true);value.Margin=new Thickness(4,8,9,7);
            line.Children.Add(name);Grid.SetColumn(value,1);line.Children.Add(value);
            Lines.Children.Add(new Border{Child=line,BorderBrush=Ink("#24543B"),BorderThickness=new Thickness(0,0,0,1)});
        }
        if(Lines.Children.Count==0)Lines.Children.Add(Text("Нет снимка для этого сеанса",17,"#9DFFBD",true));
        scroll.ScrollToHome();
    }
}
