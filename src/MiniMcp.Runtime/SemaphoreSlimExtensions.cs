namespace MiniMcp;

internal static class SemaphoreSlimExtensions
{
    internal static async ValueTask<Lease> EnterAsync(this SemaphoreSlim semaphore, CancellationToken token = default)
    {
        await semaphore.WaitAsync(token).ConfigureAwait(false);
        return new Lease(semaphore);
    }

    internal readonly struct Lease(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose()
        {
            semaphore.Release();
        }
    }
}
