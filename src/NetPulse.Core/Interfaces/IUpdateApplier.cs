namespace NetPulse.Core.Interfaces;

public interface IUpdateApplier
{
    bool ApplyUpdateAndRestart(
        string downloadedExecutablePath,
        bool runElevated,
        out string? errorMessage);
}
