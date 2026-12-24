public sealed class OneHandler
{
    /// <summary>Док</summary>
    [Transactional]
    public async Task Handle(One message)
    {
    }

    private int count;
}
