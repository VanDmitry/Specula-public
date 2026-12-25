using System;
using Specula.Instruments;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using static Specula.Desktop.Instrument;

namespace Specula.Desktop;

public partial class MainWindow
{
    void EditChannels()
    {
        if(_historyOnly)return;
        ShowChannelEditor(RuntimeState.Local);
    }
    internal void ShowChannelEditor(RuntimeState home)
    {
        try{
            if(home.Mode=="running" || ObservationControl.HasLease(home)){
                Notice.Show(this,"Сначала нажмите «Пауза» и дождитесь завершения записи. Изменения применяются только при следующем запуске наблюдения.","Каналы");
                return;
            }
            var original=RuntimeState.ReadConfig(home.Config);
            LocalObservation.ValidateTargets(original);
            var dialog=new Window{Owner=this};
            var face=Header(dialog,"Настройка каналов",924,724);
            var list=new StackPanel{Margin=new Thickness(10)};
            face.Place(new PanelFace(),22,74,880,538);
            face.Place(Scroll(list),40,92,844,502);
            void Label(string value)=>list.Children.Add(Text(value,17,"#9EFFCB",true));
            Label("Локальный профиль · Windows включена. Сохранение не запускает сбор.\nПроверяйте только разрешённые цели. Укажите пути к файлам, не их содержимое.");
            if(Delivery.Participation.Load(home)!=null)Label("Расписание и доступность проверок могут ограничиваться политикой центра.");
            bool dirty=false;
            dialog.Closing+=(_,args)=>{
                if(dirty && !Confirm("Закрыть настройки без сохранения изменений?"))args.Cancel=true;
            };
            Func<string?> Input(string name,object? initial){
                var row=new DockPanel{Margin=new Thickness(0,4,0,4)};
                var caption=Text(name,15);caption.Width=323;caption.VerticalAlignment=VerticalAlignment.Center;
                var edit=new TextBox{Text=initial?.ToString()??"",MaxLength=2048};
                edit.TextChanged+=(_,_)=>dirty=true;
                Field(edit);System.Windows.Automation.AutomationProperties.SetName(edit,name);
                row.Children.Add(caption);row.Children.Add(edit);list.Children.Add(row);
                return ()=>edit.Text.Trim() is {Length:>0} value?value:null;
            }
            Func<bool> Enabled(string title,bool initial){
                var check=new IndicatorCheck{IsChecked=initial,Content=title,Margin=new Thickness(0,17,0,6)};
                check.Click+=(_,_)=>dirty=true;
                list.Children.Add(check);return ()=>check.IsChecked==true;
            }
            var cadence=Input("Период после раунда, с",original.ControlIntervalSeconds);
            var timeout=Input("Тайм-аут, с",original.TimeoutSeconds);
            var dns=Enabled("DNS · разрешение действует для согласованного профиля",original.DnsName!=null);
            var name=Input("Имя узла DNS",original.DnsName);
            static string Need(string? v,string key)=>v??throw new InvalidDataException("Укажите "+key+".");
            static int Number(string? v,string key)=>int.TryParse(v,out int n)&&n>0?n:throw new InvalidDataException("Проверьте "+key+".");
            Func<HttpsTarget?> Https(bool direct,HttpsTarget? target){
                string title=direct?"Прямой HTTPS":"HTTPS рабочего туннеля";
                var enabled=Enabled(title,target!=null);
                var url=Input("Адрес HTTPS",target?.Url);
                var expected=Input("Ожидаемый внешний IP",target?.ExpectedAddress);
                var connect=Input("IP сервиса",target?.ConnectAddress);
                var idx=direct?Input("Индекс физического интерфейса",target?.InterfaceIndex):null;
                var source=direct?Input("Исходный IP",target?.SourceAddress):null;
                var socks=direct?null:Input("Локальный SOCKS5 · при наличии",target?.SocksAddress);
                var trust=Input("Путь к корневому PEM · при наличии",target?.TrustRootPem);
                return ()=>!enabled()?null:new HttpsTarget(new Uri(Need(url(),title),UriKind.Absolute),Need(expected(),"ожидаемый IP"),
                    connect(),direct?Number(idx!(),"индекс интерфейса"):null,source?.Invoke(),socks?.Invoke(),trust());
            }
            var direct=Https(true,original.Direct);var working=Https(false,original.Working);
            var ssh=original.Ssh;
            var useSsh=Enabled("SSH · только выделенный сервер метрик",ssh!=null);
            Func<SshTarget?> SshEditor(){
                if(ssh?.Restricted==true){
                    Label("Выделенный SSH защищён Windows. Отключение SSH также отключает связанный AWG.");
                    return ()=>useSsh()?ssh:null;
                }
                var host=Input("Сервер SSH",ssh?.Host);
                var port=Input("Порт SSH",ssh?.Port??22);
                var user=Input("Имя пользователя SSH",ssh?.User);
                var known=Input("Путь к known_hosts",ssh?.KnownHosts);
                var identity=Input("Путь к ключу · при наличии",ssh?.IdentityFile);
                var local=Input("Исходный IP · при привязке",ssh?.SourceAddress);
                var index=Input("Индекс интерфейса · при привязке",ssh?.InterfaceIndex);
                var alias=Input("Псевдоним узла · при наличии",ssh?.HostKeyAlias);
                return ()=>useSsh()?new SshTarget(Need(host(),"сервер"),Need(user(),"имя пользователя"),Need(known(),"known_hosts"),
                    identity(),local(),Number(port(),"порт"),index()==null?null:Number(index(),"индекс"),alias()):null;
            }
            var readSsh=SshEditor();
            Label((original.AwgBinding!=null ? "AWG требует подтверждения простоя через SSH. " : "AWG без привязки. ")+
                (original.XrayBinding!=null ? "Xray с локальной привязкой." : "Xray без привязки."));
            Footer(face,dialog);
            face.Place(Key("Сохранить профиль",()=>{
                try{
                    var selected=readSsh();
                    if(selected?.Restricted==true && ssh?.Restricted!=true)
                        throw new InvalidDataException("Для защищённого SSH нужна локальная привязка.");
                    var next=original with{ControlIntervalSeconds=Number(cadence(),"период"),TimeoutSeconds=Number(timeout(),"тайм-аут"),
                        DnsName=dns()?Need(name(),"имя DNS"):null,Direct=direct(),Working=working(),
                        Ssh=selected,AwgBinding=selected==null?null:original.AwgBinding};
                    LocalObservation.ValidateTargets(next);
                    if(next==original){dirty=false;dialog.Close();return;}
                    if(!Confirm("Сохранить изменённые цели для следующих наблюдений? Включённые сетевые проверки при запуске обратятся к указанным серверам. После изменения профиля проверьте решение DNS."))return;
                    if(home.Mode=="running" || ObservationControl.HasLease(home) || RuntimeState.ReadConfig(home.Config)!=original)
                        throw new InvalidDataException("Условия изменились. Откройте настройки заново.");
                    RuntimeState.SaveConfig(home.Config,next,original);
                    if(RuntimeState.ReadConfig(home.Config)!=next)throw new IOException();
                    dirty=false;dialog.Close();
                    if(next.DnsName!=null && !LocalObservation.HasDnsPermission(home,next))DnsChoice();
                }catch(InvalidDataException ex){Notice.Show(dialog,ex.Message,"Каналы");}
                catch(Exception){Notice.Show(dialog,"Проверьте адреса и доступность локальных настроек.","Каналы");}
            },true),38,628,KeyGeometry.FooterWidth,KeyGeometry.Height);
            dialog.ShowDialog();
        }catch(Exception){Notice.Show(this,"Не удалось проверить локальный профиль. Изменения не применены.","Каналы");}
    }
}
