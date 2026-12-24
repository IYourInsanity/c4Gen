public sealed class OldHandler
{
    [Obsolete("x")]
    public async Task Handle(Old message)
    {
    }

    private int count;
}
