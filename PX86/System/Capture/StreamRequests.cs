using System.Collections.Concurrent;
using System.Diagnostics;

namespace PX86;

// A page's platform requests. The network work runs elsewhere; its outcome is applied by
// Poll, on the thread that draws the page.
internal sealed class StreamRequests
{
    private readonly ConcurrentQueue<(int Session, Action Apply)> results = new();
    private CancellationTokenSource closing = new();
    private Action signal = () => { };
    private int session;

    internal string Status = "";
    internal bool Working { get; private set; }

    // Abandons whatever still runs.
    internal void Reset(Action? changed = null)
    {
        closing.Cancel();
        closing = new CancellationTokenSource();
        session++;
        signal = changed ?? (() => { });
        Working = false;
        Status = "";
    }

    // True when something changed on screen.
    internal bool Poll()
    {
        bool changed = false;
        while (results.TryDequeue(out var result))
        {
            if (result.Session != session) continue;
            result.Apply();
            changed = true;
        }
        return changed;
    }

    // Continues a login that is still valid.
    internal void Restore(StreamPlatform platform)
    {
        if (!platform.CanSignIn) return;
        Start(platform, platform.SignedIn ? "" : "Checking your " + platform.Name + " login...", async token =>
        {
            await platform.Restore(token).ConfigureAwait(false);
            return () => Status = "";
        });
    }

    internal void LogIn(StreamPlatform platform, Action done)
    {
        int from = session;
        Start(platform, "Contacting " + platform.Name + "...", async token =>
        {
            StreamSignIn request = await platform.SignIn(token).ConfigureAwait(false);
            Post(from, () => Status = "Approve PX86 in your browser. Code: " + request.UserCode);
            Process.Start(new ProcessStartInfo(request.Url) { UseShellExecute = true })?.Dispose();
            await request.Completed(token).ConfigureAwait(false);
            return () => { Status = ""; done(); };
        });
    }

    internal void LogOut(StreamPlatform platform) =>
        Start(platform, "", async _ => { await platform.SignOut().ConfigureAwait(false); return () => { }; });

    // One at a time: the page disables its controls while Working.
    internal void Start(StreamPlatform platform, string status, Func<CancellationToken, Task<Action>> work)
    {
        Working = true;
        Status = status;
        Run(platform, work, () => Working = false);
    }

    internal void Run(StreamPlatform platform, Func<CancellationToken, Task<Action>> work, Action done)
    {
        int from = session;
        CancellationToken token = closing.Token;
        _ = Task.Run(async () =>
        {
            Action apply;
            try { apply = await work(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (StreamPlatformException ex) { apply = () => Status = ex.Message; }
            catch (Exception ex)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, platform.Name + " request failed: " + ex.GetType().Name);
                apply = () => Status = "The " + platform.Name + " request failed.";
            }
            Post(from, () => { done(); apply(); });
        });
    }

    private void Post(int from, Action apply)
    {
        results.Enqueue((from, apply));
        signal();
    }
}
