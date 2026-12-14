using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Platform.Storage;

using Tmds.DBus.Protocol;

using Heresy.UserInterface.Dialogs;
using Heresy.UserInterface.Documents;

using NUnit.Framework;

namespace Heresy.Tests.UserInterface;

[TestFixture]
public sealed class LinuxPortalOpenDialogTests
{
	[Test]
	public void PortalRequestContainsFiltersDefaultAndTypedCopyLinkChoice()
	{
		var options = SampleImportPicker.CreateOptions(
			new FilePickerFileType("Audio sample") { Patterns = ["*.wav", "*.flac"] },
			new FilePickerFileType("Heresy song") { Patterns = ["*.hm", "*.hm.json"] });
		var request = LinuxPortalOpenDialog.CreateRequestOptions(options, "token");
		Assert.That(request["handle_token"].GetString(), Is.EqualTo("token"));
		Assert.That(request["modal"].GetBool(), Is.True);
		Assert.That(request["multiple"].GetBool(), Is.True);
		Assert.That(request["accept_label"].GetString(), Is.EqualTo("Import"));
		var filters = request["filters"].GetArray<VariantValue>();
		Assert.That(filters.Select(f => f.GetItem(0).GetString()),
			Is.EqualTo(new[] { "Audio sample", "Heresy song", "All supported", FilePickerFileTypes.All.Name }));
		Assert.That(filters[2].GetItem(1).GetArray<VariantValue>().Select(f => f.GetItem(1).GetString()),
			Is.EqualTo(new[] { "*.wav", "*.flac", "*.hm", "*.hm.json" }));
		Assert.That(filters[3].GetItem(1).GetItem(0).GetItem(1).GetString(), Is.EqualTo("*"));
		// VariantValue's equality is deliberately shallow for composites.
		var current = request["current_filter"];
		Assert.That(current.GetItem(0).GetString(), Is.EqualTo("All supported"));
		Assert.That(current.GetItem(1).GetArray<VariantValue>().Select(entry =>
			(entry.GetItem(0).GetUInt32(), entry.GetItem(1).GetString())),
			Is.EqualTo(filters[2].GetItem(1).GetArray<VariantValue>().Select(entry =>
				(entry.GetItem(0).GetUInt32(), entry.GetItem(1).GetString()))));
		var choice = request["choices"].GetArray<VariantValue>().Single();
		Assert.That(choice.GetItem(0).GetString(), Is.EqualTo(LinuxPortalOpenDialog.ModeChoiceId));
		Assert.That(choice.GetItem(1).GetString(), Is.EqualTo("Import mode"));
		Assert.That(choice.GetItem(3).GetString(), Is.EqualTo("copy"));
		var actions = choice.GetItem(2).GetArray<VariantValue>();
		Assert.That(actions.Select(a => a.GetItem(0).GetString()), Is.EqualTo(new[] { "copy", "link" }));
		Assert.That(actions.Select(a => a.GetItem(1).GetString()), Is.EqualTo(new[] { "Add As Copy", "Add As Link" }));
	}

	[Test]
	public void RequestPathUsesConnectionUniqueNameAndToken()
	{
		Assert.That(LinuxPortalOpenDialog.ExpectedRequestPath(":1.234", "heresy_test"),
			Is.EqualTo("/org/freedesktop/portal/desktop/request/1_234/heresy_test"));
	}

	private static Dictionary<string, VariantValue> Results(params (string Id, string Mode)[] choices)
		=> new()
		{
			["uris"] = VariantValue.Array(new[] { "file:///tmp/a%20b.wav", "file:///tmp/song.hm" }),
			["choices"] = new Tmds.DBus.Protocol.Array<Struct<string, string>>(
				choices.Select(choice => Struct.Create(choice.Id, choice.Mode))).AsVariantValue(),
		};

	[TestCase("copy", SampleImportMode.Copy)]
	[TestCase("link", SampleImportMode.Link)]
	[TestCase("unknown", null)]
	public void SuccessfulResponseDecodesPathsAndReportedChoice(string action, SampleImportMode? mode)
	{
		var selection = LinuxPortalOpenDialog.ParseResponse(0, Results((LinuxPortalOpenDialog.ModeChoiceId, action)))!;
		Assert.That(selection.Paths, Is.EqualTo(new[]
		{
			new Uri("file:///tmp/a%20b.wav").LocalPath, new Uri("file:///tmp/song.hm").LocalPath,
		}));
		Assert.That(selection.Mode, Is.EqualTo(mode));
	}

	[Test]
	public void MissingOrAmbiguousChoiceRetainsAcceptedPathsWithoutGuessing()
	{
		var results = Results();
		Assert.That(LinuxPortalOpenDialog.ParseResponse(0, results)!.Mode, Is.Null);
		results.Remove("choices");
		Assert.That(LinuxPortalOpenDialog.ParseResponse(0, results)!.Mode, Is.Null);
		results["choices"] = VariantValue.String("link");
		Assert.That(LinuxPortalOpenDialog.ParseResponse(0, results)!.Mode, Is.Null);
		var duplicate = Results((LinuxPortalOpenDialog.ModeChoiceId, "copy"), (LinuxPortalOpenDialog.ModeChoiceId, "link"));
		Assert.That(LinuxPortalOpenDialog.ParseResponse(0, duplicate)!.Mode, Is.Null);
	}

	[Test]
	public void CancellationIsNotAnErrorAndOtherFailureIsNotCancellation()
	{
		var empty = new Dictionary<string, VariantValue>();
		Assert.That(LinuxPortalOpenDialog.ParseResponse(1, empty), Is.Null);
		Assert.Throws<InvalidOperationException>(() => LinuxPortalOpenDialog.ParseResponse(2, empty));
		Assert.Throws<InvalidOperationException>(() => LinuxPortalOpenDialog.ParseResponse(0, empty));
	}

	[TestCase("https://example.com/tone.wav")]
	[TestCase("file://remotehost/tone.wav")]
	[TestCase("file:///tmp/tone.wav?query")]
	public void NonLocalOrMalformedUriIsRefused(string uri)
	{
		var results = Results();
		results["uris"] = VariantValue.Array(new[] { uri });
		Assert.Throws<InvalidOperationException>(() => LinuxPortalOpenDialog.ParseResponse(0, results));
	}
}
