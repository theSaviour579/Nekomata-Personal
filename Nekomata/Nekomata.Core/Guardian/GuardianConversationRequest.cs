using Nekomata.AI.Models;
using Nekomata.Models.Workspace;

namespace Nekomata.Core.Guardian;

public class GuardianConversationRequest
{
    public string UserMessage { get; set; } = "";
    public string IntentMessage { get; set; } = "";

    public NekomataWorkspace Workspace { get; set; } = new();

    public DateTime CurrentTime { get; set; }

    /// <summary>
    /// The message came from the web (the web app's own chat, or a command sent to the desktop from the "Your PC" page).
    /// Approving or sending prepared messages and closing loops are then refused: they're done at the desk.
    /// </summary>
    public bool Remote { get; set; }

    public IReadOnlyList<GuardianChatTurn> Conversation
    {
        get;
        set;
    }
    = [];
}
