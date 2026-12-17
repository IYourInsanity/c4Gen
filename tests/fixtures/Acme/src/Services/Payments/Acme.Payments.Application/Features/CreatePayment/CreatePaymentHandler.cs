using Acme.Shared.Contracts;
using Wolverine;

namespace Acme.Payments.Application.Features.CreatePayment;

public sealed record CreatePayment(decimal Amount);

public sealed class CreatePaymentHandler(IMessageBus bus)
{
    public async Task Handle(CreatePayment command)
    {
        var id = Guid.NewGuid();
        await bus.PublishAsync(new PaymentCreated(id, command.Amount));
    }
}
