using System.IO;

namespace TrueFrame.Services;

public sealed class CrashWatchdogService
{
    private readonly string _flag;
    private readonly Func<Task>? _reset;
    private CancellationTokenSource? _timer;

    public CrashWatchdogService(string dataDirectory, Func<Task>? resetGpuOffsets)
    {
        _flag = Path.Combine(dataDirectory, "pending_oc.flag");
        _reset = resetGpuOffsets;
    }

    /// <summary>Call BEFORE applying any overclock or undervolt.</summary>
    public void Arm()
    {
        _timer?.Cancel();
        using (var stream = new FileStream(_flag, FileMode.Create))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(DateTimeOffset.UtcNow.ToString("O"));
            writer.Flush();
            stream.Flush(flushToDisk: true); // must survive a hard crash
        }
        _timer = new CancellationTokenSource();
        _ = ClearWhenStableAsync(_timer.Token);
    }

    public void ConfirmStable()
    {
        _timer?.Cancel();
        File.Delete(_flag);
    }

    private async Task ClearWhenStableAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60), token);
            File.Delete(_flag);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Returns a user notice if the last overclock was never confirmed.</summary>
    public async Task<string?> RecoverAsync()
    {
        if (!File.Exists(_flag)) return null;
        if (_reset is null)
            return "An unconfirmed overclock was detected. Reset GPU offsets to 0 MHz manually.";
        await _reset();   // if this throws, the flag stays for the next start
        File.Delete(_flag);
        return "The last overclock was not confirmed stable. GPU offsets were reset to 0 MHz.";
    }
}
