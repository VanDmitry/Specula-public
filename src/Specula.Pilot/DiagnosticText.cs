using System.Collections.Generic;
using System.Globalization;
using Channel = global::Specula.Channel;

namespace Specula.UiLab;

internal static class DiagnosticText
{
    static readonly CultureInfo Russian=CultureInfo.GetCultureInfo("ru-RU");

    // ExtraDetail follows the state description. The caller already shows total duration.
    internal static string For(Observation row)
    {
        if(row.Pair!=null || row.Code is "ssh_pair_v1" or "unconfigured" or "fresh_not_due" or
            "peer_busy" or "agent_busy" || LocalFaults.Describe(row) is not {} f) return "";
        string? Evidence(string key)=>row.Evidence?.GetValueOrDefault(key);
        bool describedDenial=f.SystemCode==10013 && row.State==ProbeState.Unavailable &&
            Evidence("exception_type")=="SocketException" && f.BoundIndex!=null &&
            (row.Source==Channel.Internet && row.Code=="probe_error" && Evidence("path")=="bound" &&
                Evidence("address_source")=="pinned" ||
             row.Source==Channel.Xray && row.Code=="agent_inconclusive" && Evidence("stage")=="tcp_attempt" &&
                Evidence("path")=="physical" && Evidence("agent_version")=="1-xray" &&
                row.Metrics is {} m && m.GetValueOrDefault("attempts")==1 && m.GetValueOrDefault("tx_bytes",-1)==0 &&
                m.GetValueOrDefault("rx_bytes",-1)==0 && !m.ContainsKey("https_ms") && !m.ContainsKey("http_status"));
        var lines=new List<string>();
        var facts=new List<string>();
        string? stage=f.Stage switch
        {
            "ssh_connect"=>"установка сеанса SSH",
            "ssh_command"=>"выполнение команды SSH",
            "ssh_output" when row.Code!="ssh_invalid_sample"=>"чтение ответа SSH",
            "ssh_process"=>"вызов клиента SSH",
            "awg_idle" when row.Code!="peer_state_unverified"=>"проверка простоя AWG",
            "awg_prepare"=>"подготовка AWG",
            "awg_start"=>"запуск модуля AWG",
            "awg_input"=>"передача задания модулю AWG",
            "awg_reply"=>"ожидание ответа модуля AWG",
            "awg_exit"=>"завершение модуля AWG",
            "udp_attempt" when row.Code!="handshake_timeout"=>"отправка UDP",
            "tcp_attempt" when !describedDenial && row.Code!="tcp_failed"=>"внешнее соединение TCP",
            "tcp" when !describedDenial && row.Code is not ("tcp_timeout" or "tcp_failed")=>"соединение TCP",
            "tls" when row.Code is not ("tls_timeout" or "tls_failed")=>"проверка TLS",
            "http" when row.Code is "probe_error" or "http_failed"=>"обмен HTTP",
            "physical_helper"=>"локальный модуль физического канала",
            "preflight" when row.Code is "probe_error" or "ssh_unavailable"=>"допуск к измерению",
            _=>null
        };
        if(stage!=null) facts.Add("Этап — "+stage);
        if(!describedDenial && f.SystemCode is int code)
            facts.Add(code switch
            {
                5 or 10013=>$"ОС отклонила доступ ({code})",
                10054=>"соединение сброшено (10054)",
                _=>$"код ОС {code}"
            });
        if(f.HttpStatus is int http && row.Metrics?.ContainsKey("local_http_status")!=true &&
            row.Metrics?.ContainsKey("http_status")!=true) facts.Add($"HTTP {http}");
        if(facts.Count>0) lines.Add(string.Join(" · ",facts));

        if(row.Source==Channel.Server && f.Reason!=Evidence("ssh_reason"))
        {
            string? detail=f.Reason switch
            {
                "host_key"=>"Ключ сервера SSH не принят.",
                "authentication"=>"Вход по SSH отклонён.",
                "refused"=>"Соединение с SSH отклонено.",
                "unreachable"=>"Сеть или узел SSH недоступны.",
                "command_exit"=>"Команда SSH завершилась с ошибкой.",
                "timeout" when row.Code!="probe_timeout_unclassified"=>"Истекло время ожидания SSH.",
                "not_allowed"=>"Нет допуска к измерению SSH.",
                "io" when f.SystemCode==null=>"Ошибка ввода-вывода.",
                "crypto"=>"Ошибка криптографической операции.",
                "transport" when f.SystemCode==null=>"Ошибка транспорта SSH.",
                _=>null
            };
            if(detail!=null) lines.Add(detail);
        }
        var times=new List<string>();
        void Time(string key,string label)
        {
            if(times.Count>=3 || !f.CompletedMs.TryGetValue(key,out double ms) || ms is not (>0 and <=120000)) return;
            times.Add(label+" "+(ms<0.001?"<0,001":ms.ToString("0.###",Russian))+" мс");
        }
        switch(row.Source)
        {
            case Channel.Server:
                Time("ssh_connect","Установка сеанса SSH с аутентификацией");
                Time("ssh_command","Команда SSH");
                Time("ssh_output","Чтение ответа");
                break;
            case Channel.Awg:
                Time("awg_write","Запись UDP");
                Time("awg_handshake","От начала записи до рукопожатия");
                break;
            case Channel.Xray: Time("outer_tcp","Внешнее соединение TCP"); break;
            case Channel.Network: Time("dns","Запрос DNS"); break;
            default:
                Time("tcp","Соединение TCP");
                Time("negotiation","Согласование");
                Time("https","Проверка HTTPS");
                break;
        }
        if(times.Count>0) lines.Add(string.Join(" · ",times));
        var path=new List<string>();
        if(f.BoundIndex is int bound) path.Add($"Привязка к интерфейсу №{bound}");
        if(f.InterfaceIndex is int actual) path.Add($"Интерфейс по адресу сокета №{actual}");
        if(f.Route=="unverified" && path.Count>0 && row.Code!="agent_path_unverified")
            path.Add("маршрут не подтверждён");
        if(path.Count>0) lines.Add(string.Join(" · ",path));
        return string.Join("\n",lines);
    }
}
