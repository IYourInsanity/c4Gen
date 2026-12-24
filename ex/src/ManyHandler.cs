public sealed class ManyHandler
{
    [Transactional, RetryNow(typeof(TimeoutException), 50)]
    // почему
    [LocalQueue("a://b[0]")]
    public async Task Handle(Many message)
    {
    }

    private int count;
}
