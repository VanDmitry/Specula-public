using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Specula.Delivery;

namespace Specula.Receiver;

// Administrative use on NodeA. The participant application never ships this entry point.
internal static class Operator
{
    static readonly JsonSerializerOptions Editing = new(Wire.Options)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        RespectRequiredConstructorParameters = true
    };

    static string ReadHidden(string role)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) throw new InvalidOperationException();
        Console.Write($"Токен {role} (ввод скрыт) › ");
        Span<char> buffer=stackalloc char[64];
        try
        {
            int n=0;
            while(true)
            {
                var key=Console.ReadKey(true);
                if(key.Key==ConsoleKey.Enter) break;
                if(key.Key==ConsoleKey.Backspace) { if(n>0) n--; continue; }
                if(n==buffer.Length || !char.IsAsciiHexDigit(key.KeyChar)) throw new InvalidDataException();
                buffer[n++]=key.KeyChar;
            }
            if(n!=buffer.Length) throw new InvalidDataException();
            return new string(buffer);
        }
        finally { buffer.Clear(); Console.WriteLine(); }
    }

    static Guid Id(string value) =>
        Guid.TryParseExact(value,"D",out var id) && id!=Guid.Empty ? id : throw new InvalidDataException();

    static FileStream Local(string path,FileMode mode,FileShare share=FileShare.None)
    {
        if(!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
           new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed) throw new InvalidDataException();
        for(var dir=Directory.GetParent(path);dir!=null;dir=dir.Parent)
            if(dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        if(File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();
        return new FileStream(path,mode,mode==FileMode.Open ? FileAccess.Read : FileAccess.Write,share);
    }

    static void WriteNew(string path, byte[] bytes)
    {
        using var output=Local(path,FileMode.CreateNew);
        output.Write(bytes);
        output.Flush(true);
    }

    internal static string Describe(Station station,DateTimeOffset now,StationFault? report=null)
    {
        var last=station.Last;
        var age=now-station.ReceivedUtc;
        string time(DateTimeOffset? utc) => utc?.ToOffset(TimeSpan.FromHours(3))
            .ToString("dd.MM.yyyy HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture) ?? "—";
        string read=station.Centre switch
        {
            null => "нет отметки чтения",
            var r when r.Node!=last.Node || r.Beat==Guid.Empty => "ошибка привязки чтения",
            var r when r.Beat!=last.Beat => $"прочитан другой маяк {time(r.ReadUtc)}",
            var r when r.ReadUtc<station.ReceivedUtc || r.ReadUtc>now => "сверить часы чтения",
            var r => $"последний маяк прочитан {time(r.ReadUtc)}"
        };
        string activity=age<TimeSpan.Zero ? "сверить часы" :
            age>TimeSpan.FromDays(30) ? "недоступен более 30 суток, текущее состояние неизвестно" :
            age>TimeSpan.FromDays(7) ? "нет связи более 7 суток" :
            age>DeliveryCycle.Cadence*2 ? "нет свежего маяка" : "свежий маяк";
        var config=station.Config;
        string applied=config==null ? "локальная" :
            config.Version==last.AppliedVersion && last.AppliedUtc!=null ? "применение подтверждено" : "нет подтверждения";
        if (report?.Node==last.Node && report.Beat==last.Beat && report.Fault?.Matches(config)==true)
        {
            var reason=report.Fault.Code switch
            {
                "older"=>"устаревшая редакция",
                "conflict"=>"конфликт содержимого версии",
                "invalid"=>"параметры вне допустимых границ",
                "target"=>"цель не соответствует локальному профилю",
                "dns_scope"=>"изменена область согласия DNS",
                "dns_choice"=>"нет действующего согласия DNS",
                "direct_binding"=>"нет привязки прямого HTTPS",
                "ssh_binding"=>"нет привязки SSH",
                "both_bindings"=>"нет привязок прямого HTTPS и SSH",
                "network_unknown"=>"состояние интерфейсов неизвестно",
                _=>"требуется проверка локального профиля"
            };
            applied=(config!.Version==last.AppliedVersion?"применена, проверка не пройдена":"отклонена")+" · "+reason;
        }
        return $"{last.Node:D} · {activity} · МСК\n"+
            $"  Отметка узла {time(last.SentUtc)} · приём {time(station.ReceivedUtc)} · {last.State}\n"+
            $"  Центр · {read}\n"+
            $"  Измерение {time(last.LastMeasurementUtc)} · приём архива {time(station.LastArchiveUtc)}\n"+
            $"  Опубликована {config?.Version.ToString() ?? "—"} · применена {last.AppliedVersion} ({time(last.AppliedUtc)}) · {applied}";
    }

    internal static string DescribeBuild(StationStatus entry)
    {
        var b=entry.Build;
        if(b==null || !b.Valid(entry.Station.Last.SentUtc)) return "Версия программы по маяку неизвестна.";
        string line=$"Версия программы по маяку {b.Running}";
        if(b.CheckedUtc is not { } at) return line+" · сведений об обновлении нет";
        string result=b.Result switch {
            "verified"=>"пакет проверен, установка не подтверждена",
            "invalid"=>"несовместимые данные или неверный формат",
            "signature"=>"ошибка подписи или контрольной суммы",
            "storage"=>"ошибка доступа или места на диске",
            "cancelled"=>"проверка отменена",
            "interrupted"=>"загрузка прервана",
            _=>"нет результата"
        };
        return line+$" · группа {b.Group} · цель {b.Target??"не подтверждена"} · {result} · "+
            at.ToOffset(TimeSpan.FromHours(3)).ToString("dd.MM.yyyy HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture)+" МСК";
    }

    internal static Policy ReadDraft(string path,DateTimeOffset now)
    {
        using var file=Local(path,FileMode.Open);
        if(file.Length is 0 or >8192) throw new InvalidDataException();
        var policy=JsonSerializer.Deserialize<Policy>(file,Editing) ?? throw new InvalidDataException();
        policy.Validate(now);
        return policy;
    }

    internal static async Task<int> Execute(string[] args, Func<string,string>? input=null,
        HttpMessageHandler? adapter=null,Action<string>? output=null)
    {
        input ??= ReadHidden;
        output ??= Console.WriteLine;
        if(args is ["status-local",var sitePath])
        {
            Site site;
            using (var file=Local(sitePath,FileMode.Open,FileShare.Read))
            {
                if(file.Length is 0 or >65536) throw new InvalidDataException();
                var bytes=new byte[file.Length];
                file.ReadExactly(bytes);
                site=Wire.Decode<Site>(bytes);
            }
            return LocalReceiver.Inspect(site,output);
        }
        if(args is ["check-local",_,_,_] or ["draft-local",_,_,_,_])
        {
            var hours=args[3];
            if(!int.TryParse(args[2],System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out int version) ||
                hours is not ("12" or "24")) throw new InvalidDataException();
            using var src=Local(args[1],FileMode.Open);
            if(src.Length is 0 or >65536) throw new InvalidDataException();
            var local=JsonSerializer.Deserialize<Settings>(src,Wire.Options) ?? throw new InvalidDataException();
            var draft=Policy.FromLocal(local,version,DateTimeOffset.UtcNow,hours=="12"?12:24);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(draft,Editing);
            if(bytes.Length>8192 || JsonSerializer.Deserialize<Policy>(bytes,Editing)!=draft)
                throw new InvalidDataException();
            bool save=args[0]=="draft-local";
            if(save) WriteNew(args[4],bytes);
            output((save?"Создан локальный черновик":"Профиль совместим с форматом Config")+
                $" v{version}. SSH {(draft.Ssh!=null?"вкл":"выкл")}, "+
                $"AWG {(draft.Awg?"вкл":"выкл")}, Direct {(draft.Direct!=null?"вкл":"выкл")}, "+
                $"Working {(draft.Working!=null?"вкл":"выкл")}. "+
                (draft.Dns==null?"DNS выключен.":"Проверьте личное согласие DNS для этого профиля.")+
                " Публикация не выполнялась.");
            return 0;
        }
        if(args is ["authorize",var directory,var who])
        {
            // Only a digest is written on StationB. No token in options, console output or settings.
            var role=who is "centre" or "publisher" ? who : Id(who).ToString("N");
            var value=input(role);
            if(value.Length!=64 || !value.All(char.IsAsciiHexDigit)) throw new InvalidDataException();
            var bytes=Encoding.ASCII.GetBytes(value);
            try { WriteNew(Path.Combine(directory,role+".sha256"),Encoding.ASCII.GetBytes(FieldArchive.Digest(bytes))); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return 0;
        }
        if(args is not (["status",_] or ["request",_,_] or ["draft",_,_,_] or ["publish",_,_,_]))
            return 2;
        var service=new Uri(args[1],UriKind.Absolute);
        string? reader=null;
        using var client=new Centre(null,service,()=>reader??=input("centre"),adapter);
        var now=DateTimeOffset.UtcNow;
        if(args[0]=="status")
        {
            var list=await client.InspectStatus(default);
            if(list.Length==0) output("Маяков ещё нет.");
            foreach(var item in list.OrderBy(s=>s.Station.Last.Node))
                output(Describe(item.Station,DateTimeOffset.UtcNow,item.Fault)+"\n  "+DescribeBuild(item));
            return 0;
        }
        var node=Id(args[2]);
        if(args[0]=="request")
        {
            await client.RequestArchive(node,default);
            output("Запрос сохранён. Доставка проверяется отдельно.");
            return 0;
        }
        if(args[0]=="draft")
        {
            var station=(await client.Inspect(default)).Single(s=>s.Last.Node==node);
            var prior=station.Config;
            var settings=new Settings();
            var next=prior==null ? new Policy(1,1,now,settings.ControlIntervalSeconds,settings.TimeoutSeconds,
                settings.Parallelism,settings.DailyLogBytes,12,null,null,null,null) :
                prior with {Version=checked(prior.Version+1),IssuedUtc=now};
            WriteNew(args[3],JsonSerializer.SerializeToUtf8Bytes(next,Editing));
            output(prior==null ? "Первый черновик пассивный. Проверьте цели. null отключает соответствующий канал." :
                "Создан черновик следующей редакции. Проверьте цели и интервалы.");
            return 0;
        }
        var policy=ReadDraft(args[3],now);
        await client.Publish(node,policy,()=>input("publisher"),default);
        output($"Версия {policy.Version} опубликована. Проверяйте применение по следующему маяку.");
        return 0;
    }

    internal static async Task<int> Run(string[] args)
    {
        try { return await Execute(args); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or JsonException or FormatException or ArgumentException or
            HttpRequestException or OperationCanceledException or OverflowException)
        {
            Console.Error.WriteLine(ex is HttpRequestException http ?
                $"Нет подтверждения операции HTTPS. Статус {http.StatusCode?.ToString() ?? "не получен"}." :
                "Проверьте параметры, локальный путь и доступ. Операция не подтверждена.");
            return 1;
        }
    }
}
