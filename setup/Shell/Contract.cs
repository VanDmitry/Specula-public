namespace Specula.Setup;
public enum SetupMode { Install, Upgrade, Repair, Installed, Blocked }
public record Assessment(SetupMode Mode, string Summary, string Details, string Destination, string Version, bool CanRemove);
// The raw fraction drives both instruments. Percent is its whole-number label.
// The first CanCancel=false report must disable cancellation synchronously.
public enum SetupPhase { Preparing, Executing, Verifying, RollingBack }
public record Step(string Text, int? Percent = null, bool CanCancel = true, double? Fraction = null,
    SetupPhase Phase = SetupPhase.Preparing, bool Reverse = false);
public record Outcome(bool Success, string Message, string? LogPath = null, bool Canceled = false);
public interface ISetup {
    Task<Assessment> CheckAsync(bool russian, CancellationToken token);
    Task<Outcome> ApplyAsync(SetupMode mode, bool remove, bool russian, IProgress<Step> progress, CancellationToken token);
}
