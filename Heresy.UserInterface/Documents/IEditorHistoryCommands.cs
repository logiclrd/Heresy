using System;

namespace Heresy.UserInterface.Documents;

/// <summary>Menu and keyboard routing for the active editor only. An editor
/// with no available local step must never fall through to song history.</summary>
public interface IEditorHistoryCommands
{
    bool CanUndo { get; }
    bool CanRedo { get; }
    event EventHandler? HistoryStateChanged;
    void ReplayHistory(bool redo);
}
