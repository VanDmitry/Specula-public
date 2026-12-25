namespace Specula;

public sealed record ParameterRow(string Section, string Name, string Value);

// A projection for display, never parsed as configuration. The settings editor can
// later work against Settings and ObservationParameters, without parsing captions.
public static class ParameterTable
{
    private static string Time(TimeSpan value) => value.TotalSeconds >= 1
        ? $"{value.TotalSeconds:0.###} с" : $"{value.TotalMilliseconds:0} мс";

    public static IEnumerable<ParameterRow> Rows(ObservationParameters? p)
    {
        const string channels = "Каналы", events = "Диагностика", disk = "Журнал", ui = "Precision";
        if (p != null)
        {
            string PerRound(bool on) => on
                ? $"По профилю, {Time(p.Control)} после раунда, тайм-аут {Time(p.ProbeTimeout)}"
                : "Отключено в профиле";
            yield return new(channels, "Windows", PerRound(true));
            yield return new(channels, "DNS внутри пробы Windows", p.Dns
                ? $"Общий тайм-аут Windows, {Time(p.Control)}, отдельное согласие"
                : "Отключено в профиле");
            yield return new(channels, "Прямой HTTPS", PerRound(p.Direct));
            yield return new(channels, "HTTPS рабочего пути", PerRound(p.Working));
            yield return new(channels, "SSH", PerRound(p.Ssh));
            if (p.RestrictedSsh)
                yield return new(channels, "SSH, защищённые метрики", "Системный маршрут, возможна зависимость от VPN");
            else if (p.Ssh)
                yield return new(channels, "SSH, соединение и keepalive",
                    $"{ObservationParameters.SshConnectSeconds} с, {ObservationParameters.SshAliveSeconds} с × {ObservationParameters.SshAliveCount}");
            yield return new(channels, "Параллельных проб", p.Parallelism.ToString());
            yield return new(events, "Разрыв наблюдений", $"> {Time(p.Gap)}");
            yield return new(events, "Свежесть покрытия", Time(p.CoverageWindow));
            yield return new(events, "Допуск часов вперёд", Time(ObservationParameters.FutureTolerance));
            yield return new(events, "Сброс после перерыва", $"> {Time(ObservationParameters.ResumeGap)}");
            yield return new(events, "Подтверждение зависания", Time(ObservationParameters.SuspectDelay));
            yield return new(events, "Проверка разрешения", Time(ObservationParameters.PermissionPoll));
            if (p.Dns) yield return new(events, "Проверка разрешения DNS", Time(ObservationParameters.DnsConsentPoll));
            yield return new(events, "Повтор при отсутствии наблюдателя", Time(ObservationParameters.WatchLaunchRetry));
            yield return new(events, "Опрос наблюдателем", Time(ObservationParameters.WatchPoll));
            yield return new(events, "Сигнал состояния", $"При изменении или через {Time(ObservationParameters.PulsePeriod)}");
            yield return new(events, "Срок сигнала в трее", Time(ObservationParameters.PulseLifetime));
            yield return new(events, "Перезапуски при сбое", string.Join(", ",
                Enumerable.Range(0,6).Select(i => ObservationParameters.RestartSeconds(i))) + " с, затем максимальный интервал");
            yield return new(events, "Сброс задержки перезапуска", Time(ObservationParameters.RestartReset));
            yield return new(events, "Остановка CLI / ожидание", $"{Time(ObservationParameters.StopGrace)} / {Time(ObservationParameters.WatchStop)}");
            yield return new(events, "Завершение процесса / GUI", $"{Time(ObservationParameters.WatchExit)} / {Time(ObservationParameters.GuiStop)}");
            yield return new(events, "Проверка остановки в трее", Time(ObservationParameters.TrayPoll));
            yield return new(disk, "Служебный журнал", $"Ротация после {ObservationParameters.WatcherLogBytes:N0} байт, не касается измерений");
            yield return new(disk, "Восстановление без снимка", $"До {ObservationParameters.ColdRecovery.TotalDays} суток");
            yield return new(disk, "Сегмент", "Сутки UTC, JSONL");
            yield return new(disk, "Размер одной записи", $"{ObservationParameters.RecordBytes:N0} байт");
            yield return new(disk, "Целевой размер сегмента", $"{p.VolumeNotice:N0} байт, без разделения записей");
            yield return new(disk, "Сжатие", "При смене суток UTC или заполнении сегмента, GZIP с проверкой SHA-256");
            yield return new(disk, "Резерв перед раундом", $"{Journal.WriteReserve:N0} байт");
            yield return new(disk, "Удаление по возрасту", "Отключено");
            yield return new(disk, "Контрольная точка", $"В начале и конце раунда и при изменениях каждые {ObservationParameters.CheckpointSeconds} с");
        }
        else
        {
            yield return new(channels, "Профиль источника", "Нет снимка для этого сеанса");
        }
        var scale = p ?? ObservationParameters.For(new Settings());
        yield return new(ui, "Шкала времени", p == null ? "Условная для просмотра" : "Из снимка сеанса");
        yield return new(ui, "Разрыв линии графика", $"> {Time(scale.PlotGap)}");
        yield return new(ui, "Возраст до отметки «устарело»", Time(scale.CoverageWindow));
        yield return new(ui, "Обновление видимого окна", Time(ObservationParameters.UiPoll));
        yield return new(ui, "Отсчёт до раунда", "1 с по часам Core");
        yield return new(ui, "Шаг воспроизведения", Time(ObservationParameters.Playback));
        yield return new(ui, "Раундов на экране / при чтении", $"{ObservationParameters.DisplayRounds} / {ObservationParameters.FeedRounds}");
        yield return new(ui, "Чтение журнала", $"{ObservationParameters.FeedBytes:N0} байт, до {ObservationParameters.FeedFiles} файлов и {ObservationParameters.FeedRows} записей");
        if (p!=null)
            yield return new("Каналы", "Новый AWG", p.Awg ?
                $"Интервал от {Time(p.FreshInterval)}, требуется подтверждение простоя" : "Не настроен на узле");
        yield return new("Каналы", "Новый Xray", p?.Xray==true ?
            $"Интервал от {Time(p.FreshInterval)}, требуется действующая привязка" : "Не настроен на узле");
        yield return new("Сборка", "Передача и маячок", p?.Linked == true ?
            $"Маячок {Time(Delivery.DeliveryCycle.Cadence)}, архив каждые {p.UploadHours} ч и по запросу" : p==null?"Нет снимка": "Отключены");
        if (p?.Linked == true)
        {
            yield return new("Сборка","Версия параметров",p.ConfigVersion == 0 ? "Локальная" : p.ConfigVersion.ToString());
            yield return new("Сборка","Допуск часов центра",Time(Delivery.ContactState.ClockTolerance));
            yield return new("Сборка","Связь с центром","Уведомление оператору после 7 суток, остановка измерений после 30");
        }
    }
}
