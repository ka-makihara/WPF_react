namespace WpfApp1_cmd.Services;

internal static class HeadlessTransferStart
{
    public static async Task<bool> ExecuteAsync(
        HeadlessTransferPlan plan,
        Func<HeadlessTransferPlan, CancellationToken, Task> execute,
        Action<string> log,
        Func<string, CancellationToken, Task<string?>>? readAnswer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Modules.Count == 0)
        {
            log("[Transfer] No files selected.");
            return true;
        }

        if (readAnswer != null)
        {
            while (true)
            {
                string? answer = (await readAnswer("Start transfer? Y (Yes) / N (No)", cancellationToken))?.Trim().ToUpperInvariant();
                cancellationToken.ThrowIfCancellationRequested();
                if (answer is "Y" or "YES")
                    break;
                if (answer is null or "N" or "NO" or "Q" or "QUIT")
                {
                    log("[Transfer] Cancelled before backup or transfer started.");
                    return false;
                }
                log("Enter Y or N.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await execute(plan, cancellationToken);
        return true;
    }
}
