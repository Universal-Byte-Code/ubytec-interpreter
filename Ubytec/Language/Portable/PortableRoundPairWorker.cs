namespace Ubytec.Language.Portable;

// Fixed two-participant specialization for trusted managed preparation.
// The coordinator prepares slot zero and a dedicated session worker prepares
// slot one. No worker can commit. Start/completion signals establish the
// round barrier; failures join both participants before they propagate.
internal sealed class PortableRoundPairWorker<T> : IDisposable
{
    private readonly ManualResetEventSlim start = new(false, 32);
    private readonly ManualResetEventSlim completed = new(false, 32);
    private readonly Thread worker;
    private PortableTurnKey[]? frontier;
    private T[]? proposals;
    private Func<PortableTurnKey, T>? prepare;
    private Exception? workerError;
    private bool stopping, disposed;

    internal PortableRoundPairWorker()
    {
        worker = new Thread(Work) { IsBackground = true, Name = "Ubytec pair preparation" };
        try
        {
            // Do not retain ambient host ExecutionContext on the dedicated
            // worker. Only the trusted typed adapter opts into this path.
            if (ExecutionContext.IsFlowSuppressed()) worker.Start();
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                worker.Start();
            }
        }
        catch
        {
            start.Dispose();
            completed.Dispose();
            throw;
        }
    }

    private void Work()
    {
        while (true)
        {
            start.Wait();
            start.Reset();
            if (stopping) return;
            try { proposals![1] = prepare!(frontier![1]); }
            catch (Exception error) { workerError = error; }
            finally
            {
                frontier = null;
                proposals = null;
                prepare = null;
                completed.Set();
            }
        }
    }

    internal void Prepare(PortableTurnKey[] keys, T[] output, Func<PortableTurnKey, T> action)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        completed.Reset();
        workerError = null;
        frontier = keys;
        proposals = output;
        prepare = action;
        start.Set();
        Exception? ownerError = null;
        try { output[0] = action(keys[0]); }
        catch (Exception error) { ownerError = error; }
        finally { completed.Wait(); }

        var errorFromWorker = workerError;
        workerError = null;
        if (ownerError is not null && errorFromWorker is not null)
            throw new AggregateException(ownerError, errorFromWorker);
        if (ownerError is not null) throw new AggregateException(ownerError);
        if (errorFromWorker is not null) throw new AggregateException(errorFromWorker);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopping = true;
        start.Set();
        worker.Join();
        workerError = null;
        start.Dispose();
        completed.Dispose();
    }
}
