using Acme.Shared.Contracts;

namespace Acme.History.Api;

public static class PaymentCreatedHandler
{
    public static void Handle(PaymentCreated message)
    {
        // пишет запись в историю
    }
}
