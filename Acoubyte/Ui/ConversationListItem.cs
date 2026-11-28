using Acoubyte.Storage;

namespace Acoubyte.Ui;

internal sealed record ConversationListItem(ConversationArchive.Conversation Record, bool Live, bool Verified)
{
    public string Account => Record.Peer.Fingerprint[..12] + (Verified ? " ✓" : "");

    public string Detail => Live ? "连接中" : Record.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
