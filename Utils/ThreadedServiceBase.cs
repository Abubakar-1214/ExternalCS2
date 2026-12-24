using System.Threading;

namespace CS2GameHelper.Utils;

public abstract class ThreadedServiceBase : IDisposable
{
    private Thread? _thread;
    private volatile bool _isRunning;

    protected virtual string ThreadName => nameof(ThreadedServiceBase);

    protected virtual TimeSpan ThreadTimeout { get; set; } = TimeSpan.FromSeconds(3);

    protected virtual TimeSpan ThreadFrameSleep { get; set; } = TimeSpan.FromMilliseconds(1);

    protected ThreadedServiceBase()
    {
        _thread = new Thread(ThreadStart)
        {
            Name = ThreadName,
            IsBackground = true
        };
    }

    public void Start()
    {
        if (_thread == null)
        {
            throw new ObjectDisposedException(GetType().Name);
        }

        if (_isRunning)
        {
            return;
        }

        _isRunning = true;
        _thread.Start();
    }

    public virtual void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        var thread = Interlocked.Exchange(ref _thread, null);
        if (thread == null)
        {
            return;
        }

        _isRunning = false;

        // Only attempt to interrupt/join if the thread was started and is alive.
        // Calling Interrupt/Join on an unstarted thread throws ThreadStateException.
        if (thread.IsAlive)
        {
            try
            {
                thread.Interrupt();
            }
            catch (ThreadStateException)
            {
                // thread state changed between checks; ignore and attempt to join below if possible
            }

            try
            {
                if (!thread.Join(ThreadTimeout))
                {
                    // fallback: wait indefinitely but guard against ThreadStateException
                    try
                    {
                        thread.Join();
                    }
                    catch (ThreadStateException)
                    {
                        // ignore
                    }
                }
            }
            catch (ThreadStateException)
            {
                // ignore
            }
        }
    }

    private void ThreadStart()
    {
        var lastErrorLogUtc = DateTime.MinValue;
        try
        {
            while (_isRunning)
            {
                try
                {
                    FrameAction();
                }
                catch (ThreadInterruptedException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var now = DateTime.UtcNow;
                    if ((now - lastErrorLogUtc).TotalMilliseconds > 5000)
                    {
                        lastErrorLogUtc = now;
                        Console.WriteLine($"[{ThreadName} ERROR] {ex.Message}\n{ex.StackTrace}");
                    }
                }
                Thread.Sleep(ThreadFrameSleep);
            }
        }
        catch (ThreadInterruptedException)
        {
            // expected during shutdown
        }
    }

    protected abstract void FrameAction();
}