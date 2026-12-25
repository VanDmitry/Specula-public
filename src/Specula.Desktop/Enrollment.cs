using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Specula.Delivery;

namespace Specula.Desktop;

internal static class Enrollment
{
    internal static string Read(Participation link)
    {
        byte[] raw=ProtectedData.Unprotect(Convert.FromBase64String(link.ProtectedToken),
            link.Node.ToByteArray(),DataProtectionScope.CurrentUser);
        try { return Encoding.ASCII.GetString(raw); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static void Open(Window owner, RuntimeState home)
    {
        var link=Participation.Load(home);
        bool saved=link?.HasConsent(home)==true;
        if(home.Mode=="running" || ObservationControl.HasLease(home) || home.Identity == null)
        {
            Notice.Show(owner,saved
                ? "Согласие на передачу сохранено. Повторное подтверждение не требуется. Для замены токена приостановите наблюдение."
                : "Сначала приостановите наблюдение и дождитесь завершения записи.","SPECULA");
            return;
        }
        var body=new StackPanel { Margin=new Thickness(18) };
        var dialog=new Window { Owner=owner, Title="SPECULA · Локальная сеть",Width=520,Height=510,
            Content=new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto },
            WindowStartupLocation=WindowStartupLocation.CenterOwner,FontSize=15 };
        void Label(string text) => body.Children.Add(new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,6) });
        Label("Узел "+home.Identity.NodeId);
        Label("Адрес приёмника HTTPS в LAN");
        var url=new TextBox { Text=link?.Receiver.AbsoluteUri ?? "", IsReadOnly=link!=null };
        body.Children.Add(url);
        Label(saved ? "Согласие на передачу сохранено. Токен уже задан. Введите новый только для замены." : "Индивидуальный токен участника");
        var secret=new PasswordBox { MaxLength=64 };
        body.Children.Add(secret);
        Label("При участии маячок передаёт узел, состояние, время и версию параметров каждые 5 минут. Архивы новых измерений содержат время, идентификаторы сеанса и раунда, параметры интерфейсов, имена целей, ответы DNS, IP, ручные отметки, результаты и ошибки. Архивы отправляются раз или два в сутки и по запросу. Центр может менять расписание и набор согласованных проверок. После 7 суток без подтверждения центра оператор увидит предупреждение. После 30 суток измерения остановятся. Пауза и отзыв прекращают отправку.");
        var agree=saved ? null : new IndicatorCheck { Content="Согласен на передачу этому получателю",Margin=new Thickness(0,8,0,8) };
        if(agree!=null) body.Children.Add(agree);
        Instrument.Field(url);Instrument.Field(secret);
        var submit=Instrument.Key(saved ? "Заменить токен" : "Сохранить для следующего запуска",null,true);
        submit.IsEnabled=false;
        if(agree!=null)
        {
            agree.Checked+=(_,_)=>submit.IsEnabled=true;
            agree.Unchecked+=(_,_)=>submit.IsEnabled=false;
        }
        else secret.PasswordChanged+=(_,_)=>{
            using var value=secret.SecurePassword;
            submit.IsEnabled=value.Length==64;
        };
        submit.Click+=(_,_)=>{
            if(!saved && agree?.IsChecked!=true) return;
            try
            {
                if(!Uri.TryCreate(url.Text.Trim(),UriKind.Absolute,out var service) || service.Scheme!="https" ||
                    !Participation.IsLocalService(service) || secret.Password.Length!=64 ||
                    !System.Linq.Enumerable.All(secret.Password,char.IsAsciiHexDigit)) throw new InvalidDataException();
                byte[] raw=Encoding.ASCII.GetBytes(secret.Password);
                try
                {
                    var cipher=ProtectedData.Protect(raw,home.Identity.NodeId.ToByteArray(),DataProtectionScope.CurrentUser);
                    Participation.Record(home,service,Convert.ToBase64String(cipher),saved ? link : null);
                }
                finally { CryptographicOperations.ZeroMemory(raw); secret.Clear(); }
                dialog.DialogResult=true;
            }
            catch(Exception) { Notice.Show(dialog,"Проверьте локальный адрес HTTPS, токен и состояние профиля.","SPECULA"); }
        };
        body.Children.Add(submit);
        Instrument.Dress(dialog,body,"Локальная сеть",880,690);
        bool dirty=false;
        url.TextChanged+=(_,_)=>dirty=true;
        secret.PasswordChanged+=(_,_)=>dirty=true;
        if(agree!=null) agree.Click+=(_,_)=>dirty=true;
        dialog.Closing+=(_,args)=>{
            if(dirty && dialog.DialogResult!=true && Notice.Show(dialog,"Закрыть без сохранения данных подключения?",
                "Локальная сеть",MessageBoxButton.YesNoCancel)!=MessageBoxResult.Yes)args.Cancel=true;
        };
        try { dialog.ShowDialog(); }
        finally { secret.Clear(); }
    }
}
