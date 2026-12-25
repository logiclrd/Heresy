using System;
using System.Threading.Tasks;
using Heresy.Render.Realtime;
using Heresy.Core.Objects;

namespace Heresy.UserInterface.PatternEditing;

/// <summary>Editor-facing access to the isolated Hold domain and the actual
/// current renderer's manual-channel volume publication.</summary>
public sealed record PatternInputAuditionActions(
	Func<PatternEditorPlaybackCursor, LivePlaybackEvent, Task> SendHoldAsync,
	Func<PatternEditorPlaybackCursor, int, double> ReadChannelVolume,
	Func<PatternEditorPlaybackCursor, int, ObjectId>? ReadChannelSource = null);
