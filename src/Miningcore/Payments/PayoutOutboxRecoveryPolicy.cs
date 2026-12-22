using Miningcore.Persistence.Model;

namespace Miningcore.Payments;

internal static class PayoutOutboxRecoveryPolicy
{
    internal static PayoutBalanceReservation[] CreateReservations(PayoutOutboxRecord openBatch,
        IReadOnlyList<Balance> currentBalances, DateTime missingBalanceVersion)
    {
        if(openBatch?.Status == PayoutOutboxStatus.Prepared)
        {
            if(openBatch.Reservations == null || openBatch.Reservations.Length == 0)
                throw new InvalidOperationException(
                    $"Prepared payout outbox {openBatch.BatchKey} has no durable reservations");

            return openBatch.Reservations;
        }

        return CreateReservations(openBatch?.Outputs ?? [], currentBalances, missingBalanceVersion);
    }

    internal static PayoutBalanceReservation[] CreateReservations(
        IReadOnlyList<PayoutOutboxOutput> outputs, IReadOnlyList<Balance> currentBalances,
        DateTime missingBalanceVersion)
    {
        var balancesByAddress = currentBalances.ToDictionary(x => x.Address, StringComparer.Ordinal);
        return outputs.Select(output =>
        {
            balancesByAddress.TryGetValue(output.Address, out var balance);
            return new PayoutBalanceReservation(output.Address, output.Amount,
                balance?.Updated ?? missingBalanceVersion);
        }).ToArray();
    }
}
