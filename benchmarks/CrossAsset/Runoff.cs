using Meridian.Contracts.CashFlows;

// Synthetic cents. Production SMM conversion feeds an isolated competing-exit and principal waterfall probe.
// No interest, fees, servicing postings or recoveries on the scheduled final balance.
internal static class Runoff
{
    internal static long[] Project(int count, int periods, bool reverse, bool correction, bool materialize)
    {
        var totals = new long[(periods + 2) * 4 * 3];
        long[]? detail = materialize ? new long[totals.Length * count] : null;
        var start = new DateOnly(2026, 1, 1);
        for (int s = 0; s < 3; s++)
        {
            var speed = ContractualCashFlowEngine.PrepaymentFraction(
                new("pool", start, start.AddMonths(1), CashFlowPrepaymentMethod.Smm, s / 100m), start, start.AddMonths(1));
            int offset = s * (periods + 2) * 4;
            long opening = 0;
            for (int row = 0; row < count; row++)
            {
                var id = reverse ? count - row - 1 : row;
                long balance = 1000000 + id + (correction && id == 1 ? 5000 : 0);
                opening += balance;
                for (int m = 0; m < periods && balance > 0; m++)
                {
                    var scheduled = balance / (periods - m);
                    var failed = id == 0 ? balance - scheduled : (balance - scheduled) / 1000;
                    var prepaid = materialize ? (long)((balance - scheduled - failed) * speed)
                        : (balance - scheduled - failed) * (long)(speed * 100m) / 100;
                    long loss = failed * 4 / 10;
                    balance -= scheduled + failed + prepaid;
                    var data = detail ?? totals;
                    int index = offset + 4 * m + (detail == null ? 0 : id * totals.Length);
                    data[index] += scheduled;
                    data[index + 1] += prepaid;
                    data[index + 2] += loss;
                    data[index + 11] += failed - loss;
                }
            }
            if (detail != null)
                for (int i = offset; i < offset + 4 * (periods + 2); i++)
                    for (int j = 0; j < count; j++)
                        totals[i] += detail[j * totals.Length + i];
            long senior = opening * 7 / 10, junior = opening / 5, residual = 0, lost = 0;
            var initialDebt = senior + junior;
            for (int m = 0; m < periods + 2; m++)
            {
                int i = offset + 4 * m;
                var cash = totals[i] + totals[i + 1] + totals[i + 3];
                lost += totals[i + 2];
                var paid = Math.Min(senior, cash);
                senior -= paid;
                cash -= paid;
                paid = Math.Min(junior, cash);
                junior -= paid;
                residual += cash - paid;
            }
            if (initialDebt - senior - junior + residual + lost != opening)
                throw new InvalidOperationException("Unreconciled principal");
        }
        return totals;
    }
}
