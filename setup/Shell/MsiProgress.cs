namespace Specula.Setup;

// MSI supplies estimates in ticks for each phase. Script generation has no
// installation percentage. Only the engine's subsequent verification proves success.
internal sealed class MsiProgress(IProgress<Step> output, bool russian, bool remove)
{
    readonly string operation = remove
        ? (russian ? "Прогресс удаления" : "Removal progress")
        : (russian ? "Прогресс установки" : "Installation progress");
    readonly string preparing = russian ? "Подготовка сценария MSI" : "Preparing MSI script";
    long total, moved, perAction;
    bool reverse;
    Step? previous;
    internal bool RollingBack { get; private set; }
    readonly string rollback = russian ? "Откат изменений" : "Rolling back changes";

    internal void CloseCancellation(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The UI synchronously closes every cancel path (buttons, Esc and X).
        // A request already in the UI queue may have won the race.
        Publish(new(operation, CanCancel:false, Phase:SetupPhase.Executing));
        token.ThrowIfCancellationRequested();
    }

    void Publish(Step next)
    {
        if (RollingBack) next = new(rollback, CanCancel:false, Phase:SetupPhase.RollingBack);
        if (previous == next) return;
        output.Report(next);
        previous = next;
    }

    void Unknown(bool script = false)
    {
        total = moved = perAction = 0;
        Publish(new(script ? preparing : operation, CanCancel:false, Phase:script ? SetupPhase.Preparing : SetupPhase.Executing));
    }

    internal void ActionStart(bool rollbackAction = false)
    {
        perAction = 0;
        if(!rollbackAction) return;
        RollingBack = true;
        Unknown();
    }

    internal void ActionData()
    {
        if (perAction > 0) Advance(perAction);
    }

    // Field definitions: learn.microsoft.com/windows/win32/msi/parsing-windows-installer-messages
    internal void Record(int kind, int ticks, int flag = int.MinValue, int phase = int.MinValue)
    {
        if (kind == 0)
        {
            if (ticks <= 0 || flag is not (0 or 1) || phase != 0)
            {
                Unknown(phase == 1);
                return;
            }
            total = ticks;
            moved = perAction = 0;
            reverse = flag == 1;
            ReportPosition();
            return;
        }
        if (total == 0) return; // Cannot interpret a delta before a valid reset.
        switch (kind)
        {
            case 1 when flag == 0: perAction = 0; break; // Field 2 ignored.
            case 1 when flag == 1 && ticks >= 0: perAction = ticks; break;
            case 2 when ticks >= 0: Advance(ticks); break;
            case 3 when ticks >= 0 && total <= long.MaxValue - ticks:
                total += ticks;
                ReportPosition();
                break;
            default: Unknown(); break;
        }
    }

    void Advance(long ticks)
    {
        if (moved > long.MaxValue - ticks) { Unknown(); return; }
        moved += ticks;
        ReportPosition();
    }

    void ReportPosition()
    {
        // Keep the full tick count in case MSI revises the denominator later.
        long position = Math.Min(moved, total);
        if (reverse) position = total - position;
        double p = (double)position / total;
        int percent = (int)(100m * position / total);
        // Bound callback traffic. Keep sub-percent changes in the aperture target.
        if (position != 0 && position != total && previous?.Percent == percent && previous.Fraction is double last &&
            (int)(500 * last) == (int)(500 * p)) return;
        Publish(new(operation, percent, CanCancel:false, Fraction:p, Phase:SetupPhase.Executing, Reverse:reverse));
    }
}

// One operation may contain several separate MSI estimates (e.g. a major upgrade).
// These are work estimates, not elapsed time. Only verified success can display 100%.
internal sealed class OperationProgress(IProgress<Step> output, bool russian) : IProgress<Step>
{
    const int MsiEnd = 90;
    int high, start;
    bool newRange = true, rollback, verifying;
    Step? last;
    string T(string ru,string en) => russian ? ru : en;
    void Send(Step step)
    {
        if(step == last) return;
        output.Report(step);
        last = step;
    }
    public void Report(Step step)
    {
        if (rollback || verifying) return;
        if (step.Phase == SetupPhase.RollingBack)
        {
            rollback=true;
            Send(step with { Percent=null, Fraction=null, CanCancel=false });
            return;
        }
        // Never interpret the initial 100% of a backwards range as completion.
        if (step.Fraction is double fraction && fraction is >=0 and <=1)
        {
            double work=step.Reverse ? 1-fraction : fraction;
            if(newRange || work==0) start=high;
            newRange=false;
            high=Math.Max(high,start+(int)Math.Floor((MsiEnd-start)*work+1e-9));
        }
        else newRange=true;
        Send(new(T("Ход операции","Overall progress"),high,false,high/100d,SetupPhase.Executing));
    }

    public void Verify(int checkedFiles=0,int totalFiles=0)
    {
        if(rollback)return;
        verifying=true;
        int verified=totalFiles>0 ? (int)(9L*checkedFiles/totalFiles) : 0;
        high=Math.Max(high,MsiEnd+Math.Clamp(verified,0,9));
        Send(new(T("Ход операции","Overall progress"),high,false,high/100d,SetupPhase.Verifying));
    }
}
