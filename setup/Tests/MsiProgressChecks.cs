using Specula.Setup;
using System.Runtime.InteropServices;

internal static class MsiProgressChecks
{
    sealed class Sink(Action<Step> report) : IProgress<Step>
    {
        public void Report(Step value) => report(value);
    }

    // Real Windows Installer records in memory. No package or transaction.
    [DllImport("msi.dll", ExactSpelling=true)]
    static extern uint MsiCreateRecord(uint count);
    [DllImport("msi.dll", ExactSpelling=true, CharSet=CharSet.Unicode)]
    static extern uint MsiRecordSetStringW(uint record,uint field,string value);
    [DllImport("msi.dll", ExactSpelling=true)]
    static extern uint MsiCloseHandle(uint handle);

    public static void Run()
    {
        int checks = 0;
        void Check(bool success)
        {
            if (!success) throw new InvalidOperationException($"MSI progress check {checks + 1}");
            checks++;
        }

        uint handle=MsiCreateRecord(2);
        Check(handle!=0);
        try
        {
            foreach(var (a,b,rollback) in new[]{
                ("Rollback","",true), ("12:05:07","Rollback",true),
                ("RollbackCleanup","Rollback",false), ("InstallFiles","Rollback",false),
                ("InstallVeryLongActionName","Rollback",false), ("12:05:07","InstallFiles",false) })
            {
                Check(MsiRecordSetStringW(handle,1,a)==0 && MsiRecordSetStringW(handle,2,b)==0);
                Check(WindowsInstaller.IsRollback(handle)==rollback);
            }
        }
        finally { Check(MsiCloseHandle(handle)==0); }
        var combined = new List<Step>();
        var aggregate = new OperationProgress(new Sink(combined.Add),true);
        var phases = new MsiProgress(aggregate,true,false);
        phases.CloseCancellation(default);
        for (int i=0;i<3;i++)
        {
            phases.Record(0,100,0,1);
            phases.Record(0,100,0,0);
            phases.Record(2,12);
            phases.Record(3,50);
        }
        Check(combined[^1].Percent is > 12 and < 90);
        phases.Record(0,100,1,0);
        Check(combined[^1].Percent<90);
        phases.Record(2,100);
        aggregate.Verify();
        aggregate.Verify(450,855);
        aggregate.Verify(855,855);
        Check(combined[^1].Percent==99 && combined.All(s=>s is {CanCancel:false,Percent:<100}) &&
            combined.Zip(combined.Skip(1)).All(p=>p.First.Percent<=p.Second.Percent));
        var interrupted = new OperationProgress(new Sink(combined.Add),false);
        var aborted = new MsiProgress(interrupted,false,true);
        aborted.CloseCancellation(default);
        aborted.Record(0,100,0,0);
        aborted.Record(2,87);
        aborted.ActionStart(true);
        interrupted.Verify();
        Check(combined[^1] is {Phase:SetupPhase.RollingBack,Percent:null,Fraction:null});
        var steps = new List<Step>();
        var meter = new MsiProgress(new Sink(steps.Add), true, false);
        meter.Record(2, 1);
        meter.Record(3, 10);
        meter.Record(1, 100, 1);
        meter.ActionData();
        Check(steps.Count == 0);
        meter.CloseCancellation(default);
        Check(steps.Count == 1 && steps[0] is { Fraction:null, Percent:null, CanCancel:false });
        meter.Record(0, 100, 0, 1);
        meter.Record(2, 50);
        Check(steps.Count == 2 && steps[^1] is { Fraction:null, Percent:null } && steps[^1].Text != steps[0].Text);
        meter.Record(0, 600, 0, 0);
        Check(steps[^1] is { Fraction:0, Percent:0 });
        for (int i = 1; i <= 6; i++)
        {
            meter.Record(2, 99);
            Check((int)(6 * steps[^1].Fraction!.Value) == i - 1);
            meter.Record(2, 1);
            Check(steps[^1].Fraction == i / 6d && steps[^1].Percent == 100 * i / 6);
        }
        meter.Record(2, 10);
        Check(steps[^1].Fraction == 1);
        meter.Record(3, 620);
        Check(steps[^1].Fraction == .5);
        meter.Record(0, 100, 1, 0);
        Check(steps[^1].Fraction == 1);
        meter.Record(2, 25);
        Check(steps[^1].Fraction == .75);
        meter.Record(3, 100);
        Check(steps[^1].Fraction == .875);
        meter.Record(1, 25, 1);
        meter.ActionData();
        Check(steps[^1].Fraction == .75);
        meter.ActionStart();
        meter.ActionData();
        Check(steps[^1].Fraction == .75);
        meter.Record(1, 25, 1);
        meter.Record(1, int.MinValue, 0);
        meter.ActionData();
        Check(steps[^1].Fraction == .75);
        meter.Record(2, 150);
        Check(steps[^1].Fraction == 0);
        meter.Record(0, 0, 0, 0);
        meter.Record(2, 20);
        Check(steps[^1].Fraction == null);
        meter.Record(0, int.MaxValue, 0, 0);
        meter.Record(3, int.MaxValue);
        meter.Record(2, int.MaxValue);
        Check(steps[^1].Fraction == .5);
        meter.Record(2, int.MinValue);
        meter.Record(2, 1);
        Check(steps[^1].Fraction == null);
        meter.Record(0, 50, 0, 0);
        meter.Record(0, 50, 0);
        Check(steps[^1].Fraction == null);
        Check(steps.TrueForAll(step => !step.CanCancel));

        Check(!meter.RollingBack);
        meter.ActionStart(true);
        Check(steps[^1] is { Phase:SetupPhase.RollingBack, CanCancel:false, Fraction:null, Percent:null });
        meter.Record(0,200,1,0);
        meter.Record(2,20);
        Check(steps[^1].Phase==SetupPhase.RollingBack && steps[^1].Percent==null);

        foreach (bool cancelledBeforeBarrier in new[] {true, false})
        {
            using var request = new CancellationTokenSource();
            if (cancelledBeforeBarrier) request.Cancel();
            int calls = 0;
            var racing = new MsiProgress(new Sink(step =>
            {
                Check(!step.CanCancel && step.Text == "Removal progress");
                calls++;
                request.Cancel();
            }), false, true);
            try { racing.CloseCancellation(request.Token); Check(false); }
            catch (OperationCanceledException ex) { Check(ex.CancellationToken == request.Token); }
            Check(calls == (cancelledBeforeBarrier ? 0 : 1));
        }
        Console.WriteLine($"MSI progress and cancellation {checks}");
    }
}
