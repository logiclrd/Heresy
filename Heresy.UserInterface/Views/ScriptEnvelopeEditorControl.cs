using System;
using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Heresy.Core.Envelopes;
using Heresy.UserInterface.Documents;
using Heresy.UserInterface.Keyboard;

namespace Heresy.UserInterface.Views;

/// <summary>
/// Expression authoring for script Envelopes. Expression analysis happens
/// before a workspace edit; failures preserve both the old revision and the
/// active renderer snapshot. Blank release means genuinely unbounded.
/// </summary>
public sealed partial class ScriptEnvelopeEditorControl : UserControl, IScriptSourceEditor, IScriptSourceShortcutTarget, IEditorHistoryCommands
{
	private readonly DocumentWorkspace _workspace;
	private readonly ScriptEnvelopeDefinition _envelope;
	private readonly Action _close;
	private readonly Action<string> _changed;
	internal readonly TextBox _source;
	internal readonly TextBlock _expressionLabel = new()
	{
		Text = "Expression",
		FontWeight = FontWeight.SemiBold,
	};
	private string _appliedSource = string.Empty;
	internal readonly Button _save = new() { Content = "Save", IsEnabled = false };
	internal readonly TextBox _release;
	internal readonly TextBlock _message = new()
	{
		TextWrapping = TextWrapping.Wrap,
	};

	public ScriptEnvelopeEditorControl(
		DocumentWorkspace workspace, ScriptEnvelopeDefinition envelope,
		Action close, Action<string> changed, bool enableLocalHistory = true)
	{
		_workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
		_envelope = envelope ?? throw new ArgumentNullException(nameof(envelope));
		_close = close ?? throw new ArgumentNullException(nameof(close));
		_changed = changed ?? throw new ArgumentNullException(nameof(changed));
		_appliedSource = envelope.Source;
		_source = new TextBox
		{
			Text = envelope.Source,
			AcceptsReturn = true,
			TextWrapping = TextWrapping.Wrap,
			MinHeight = 110,
			MinWidth = 350,
		};
		ScriptEditorFonts.ApplyTo(_source);
		ScriptCuaClipboardShortcuts.Attach(_source);
		_release = new TextBox
		{
			Text = envelope.ReleaseDuration?.TotalSeconds.ToString(
				"R", CultureInfo.InvariantCulture) ?? string.Empty,
			PlaceholderText = "Blank = unbounded",
			MinWidth = 160,
		};
		ScriptCuaClipboardShortcuts.Attach(_release);
		_source.PropertyChanged += (_, change) =>
		{
			if (change.Property == TextBox.TextProperty) UpdateSaveAvailability();
		};
		_release.PropertyChanged += (_, change) =>
		{
			if (change.Property == TextBox.TextProperty) UpdateSaveAvailability();
		};
		_save.Click += (_, _) => Apply();
		Content = Build();
		UpdateSaveAvailability();
		if (enableLocalHistory)
			InitializeEnvelopeHistory();
	}

	public string ScriptSourceDisplayName => _envelope.Name;

	public ScriptSourceSaveShortcutRoute TryHandleSourceSaveShortcut(Visual? keySource)
	{
		if (!ScriptSourceShortcutRouting.IsWithin(keySource, _source)
			&& !ScriptSourceShortcutRouting.IsWithin(keySource, _release)
			&& !ScriptSourceShortcutRouting.IsWithin(keySource, _save))
			return ScriptSourceSaveShortcutRoute.NotApplicable;

		if (!HasUnsavedScriptSource)
			return ScriptSourceSaveShortcutRoute.SaveDocument;

		TrySaveScriptSource();
		return ScriptSourceSaveShortcutRoute.SaveLocally;
	}

	// The explicit Save/leave group is the expression and its release limit.
	private bool HasUncommittedExpression =>
		!string.Equals(_source.Text ?? string.Empty,
			_appliedSource, StringComparison.Ordinal);

	public bool HasUnsavedScriptSource => HasUncommittedExpression || HasReleaseDraft;

	private void UpdateSaveAvailability()
	{
		_expressionLabel.Text = HasUncommittedExpression ? "Expression*" : "Expression";
		_save.IsEnabled = HasUnsavedScriptSource;
	}

	public void DiscardUnsavedScriptSource()
	{
		FlushEnvelopeHistory();
		_release.Text = FormatRelease(_envelope.ReleaseDuration);
		_source.Text = _appliedSource;
		FlushEnvelopeHistory();
		UpdateSaveAvailability();
	}

	public bool TrySaveScriptSource() => Apply();

	private Control Build()
	{
		Button back = new() { Content = "← Document" };
		EditorBackNavigation.Bind(this, back, _close);
		FocusScopedDefaultButton.Bind(_save, _release);
		StackPanel fields = new()
		{
			Margin = new Thickness(18, 14),
			Spacing = 9,
			MaxWidth = 760,
			HorizontalAlignment = HorizontalAlignment.Left,
		};
		fields.Children.Add(back);
		fields.Children.Add(new TextBlock
		{
			Text = _envelope.Name + " — Script Envelope",
			FontSize = 20,
			FontWeight = FontWeight.SemiBold,
		});
		fields.Children.Add(new TextBlock
		{
			Text = ScriptEditorHelp.EnvelopeIntroduction,
			TextWrapping = TextWrapping.Wrap,
		});
		fields.Children.Add(new TextBlock
		{
			Text = "Release limit (seconds). A finite limit forces silence " +
				"at its active-time endpoint.",
			TextWrapping = TextWrapping.Wrap,
		});
		fields.Children.Add(_release);
		fields.Children.Add(_expressionLabel);
		fields.Children.Add(_source);
		fields.Children.Add(_message);
		fields.Children.Add(_save);
		fields.Children.Add(new TextBlock
		{
			Text = "Script Envelope reference",
			FontWeight = FontWeight.SemiBold,
		});
		fields.Children.Add(ScriptEditorHelp.CreateReferenceViewer(
			ScriptEditorHelp.EnvelopeReference));
		return new ScrollViewer { Content = fields };
	}

	private bool Apply()
	{
		if (!FlushEnvelopeHistory()) return false;
		if (!HasUnsavedScriptSource) return true;
		try
		{
			string text = _release.Text?.Trim() ?? string.Empty;
			TimeSpan? release = text.Length == 0
				? null : TimeSpan.FromSeconds(
					double.Parse(text, CultureInfo.InvariantCulture));
			string source = _source.Text ?? string.Empty;
			EditEnvelopeAuthored(source, release);
			_release.Text = FormatRelease(_envelope.ReleaseDuration);
			UpdateSaveAvailability();
			NotifyEnvelopeHistory();
			_message.Text = "Script Envelope saved to the song.";
			_changed("Updated script Envelope " + _envelope.Name);
			return true;
		}
		catch (Exception ex)
		{
			_message.Text = "Cannot save Envelope: " + ex.Message;
			return false;
		}
	}
}
