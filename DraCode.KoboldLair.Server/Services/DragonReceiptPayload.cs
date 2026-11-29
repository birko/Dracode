using DraCode.KoboldLair.Services;

namespace DraCode.KoboldLair.Server.Services
{
    /// <summary>
    /// The wire shape of a reply's receipt (TASK-234), on <c>dragon_message</c> as sent, saved and replayed:
    /// <c>receipt</c> { summary, changes, failed } and <c>sources</c> [{ agent, tool, output, truncated }].
    /// </summary>
    public static class DragonReceiptPayload
    {
        public static object? Receipt(TurnReceipt? receipt) => receipt == null ? null : new
        {
            summary = receipt.Summary,
            changes = receipt.Changes,
            failed = receipt.Failed
        };

        public static object? Sources(TurnReceipt? receipt) => receipt is not { Sources.Count: > 0 } ? null
            : receipt.Sources.Select(s => new { agent = s.Agent, tool = s.Tool, output = s.Output, truncated = s.Truncated }).ToList();
    }
}
