using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Platform.Storage;

using Tmds.DBus.Protocol;

using Heresy.UserInterface.Documents;

namespace Heresy.UserInterface.Dialogs;

/// <summary>Direct XDG FileChooser OpenFile request. The bus connection
/// is private to this picker; disposing it abandons any outstanding
/// request without affecting Avalonia's own portal connection.</summary>
internal static class LinuxPortalOpenDialog
{
	private const string Service = "org.freedesktop.portal.Desktop";
	private const string DesktopPath = "/org/freedesktop/portal/desktop";
	private const string FileChooser = "org.freedesktop.portal.FileChooser";
	private const string Request = "org.freedesktop.portal.Request";
	internal const string ModeChoiceId = "heresy_import_mode";
	private const string CopyChoice = "copy";
	private const string LinkChoice = "link";
	private static readonly TimeSpan SetupTimeout = TimeSpan.FromSeconds(25);

	internal static Dictionary<string, VariantValue> CreateRequestOptions(FilePickerOpenOptions options, string token)
	{
		var filters = new Tmds.DBus.Protocol.Array<Struct<string, Tmds.DBus.Protocol.Array<Struct<uint, string>>>>();
		VariantValue? currentFilter = null;
		foreach (var type in options.FileTypeFilter ?? new[] { FilePickerFileTypes.All })
		{
			// "*.*" is a Windows all-files convention, not the portal's
			// unrestricted glob (which must also match extensionless files).
			var patterns = ReferenceEquals(type, FilePickerFileTypes.All)
				? new[] { "*" } : type.Patterns?.ToArray() ?? System.Array.Empty<string>();
			var entries = new Tmds.DBus.Protocol.Array<Struct<uint, string>>(
				patterns.Select(pattern => Struct.Create(0u, pattern)));
			if (type.MimeTypes is { } mimeTypes && !ReferenceEquals(type, FilePickerFileTypes.All))
				foreach (string mimeType in mimeTypes)
					entries.Add(Struct.Create(1u, mimeType));
			if (entries.Count == 0)
				entries.Add(Struct.Create(0u, "*"));
			var filter = Struct.Create(type.Name, entries);
			filters.Add(filter);
			if (ReferenceEquals(type, options.SuggestedFileType))
				currentFilter = filter.AsVariantValue();
		}

		var actions = new Tmds.DBus.Protocol.Array<Struct<string, string>>
		{
			Struct.Create(CopyChoice, SampleImportPicker.NativeActions[0].Label),
			Struct.Create(LinkChoice, SampleImportPicker.NativeActions[1].Label),
		};
		var choices = new Tmds.DBus.Protocol.Array<Struct<string, string, Tmds.DBus.Protocol.Array<Struct<string, string>>, string>>
		{
			Struct.Create(ModeChoiceId, "Import mode", actions, CopyChoice),
		};

		var result = new Dictionary<string, VariantValue>
		{
			["handle_token"] = token,
			["modal"] = true,
			["multiple"] = options.AllowMultiple,
			["accept_label"] = "Import",
			["filters"] = filters.AsVariantValue(),
			["choices"] = choices.AsVariantValue(),
		};
		if (currentFilter is VariantValue selected)
			result["current_filter"] = selected;
		if (options.SuggestedStartLocation?.TryGetLocalPath() is string folder)
			result["current_folder"] = VariantValue.Array(System.Text.Encoding.UTF8.GetBytes(folder + "\0"));
		return result;
	}

	internal static string ExpectedRequestPath(string uniqueName, string token)
		=> $"{DesktopPath}/request/{uniqueName.TrimStart(':').Replace('.', '_')}/{token}";

	internal static async Task<NativeSampleImportSelection?> ShowAsync(string parent, FilePickerOpenOptions options,
		CancellationToken cancellationToken)
	{
		string address = DBusAddress.Session
			?? throw new InvalidOperationException("No D-Bus session bus is available.");
		using var connection = new DBusConnection(address);
		await connection.ConnectAsync().AsTask().WaitAsync(SetupTimeout, cancellationToken).ConfigureAwait(false);

		// Activate/check the service before observing its request. There
		// is no timeout on the user's actual interaction with the picker.
		uint version = await GetVersionAsync(connection).WaitAsync(SetupTimeout, cancellationToken).ConfigureAwait(false);
		if (version == 0)
			throw new InvalidOperationException("The XDG FileChooser portal is unavailable.");

		string token = "heresy_" + Guid.NewGuid().ToString("N");
		string uniqueName = connection.UniqueName
			?? throw new InvalidOperationException("The D-Bus connection has no unique name.");
		string expectedPath = ExpectedRequestPath(uniqueName, token);
		var completion = new TaskCompletionSource<PortalResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

		// The portal can emit Response before returning from OpenFile.
		// Subscribe to the token-derived path before making that call.
		using var observer = await connection.WatchSignalAsync<PortalResponse>(
			Service, expectedPath, Request, "Response", ReadResponse,
			notification =>
			{
				if (notification.IsCompletion)
					completion.TrySetException(notification.Exception);
				else
					completion.TrySetResult(notification.Value);
			},
			flags: ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnConnectionFailed
				| ObserverFlags.EmitOnOwnerChanged | ObserverFlags.EmitOnReaderFailed,
			emitOnCapturedContext: false).AsTask().WaitAsync(SetupTimeout, cancellationToken).ConfigureAwait(false);

		ObjectPath actualPath = await OpenFileAsync(connection, parent, options.Title ?? "Import samples",
			CreateRequestOptions(options, token)).WaitAsync(SetupTimeout, cancellationToken).ConfigureAwait(false);
		if (!string.Equals(actualPath.ToString(), expectedPath, StringComparison.Ordinal))
			throw new InvalidOperationException($"The portal returned unexpected request path '{actualPath}' (expected '{expectedPath}').");

		var response = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
		var selection = ParseResponse(response.Code, response.Results);
		Console.Error.WriteLine($"Linux import portal: response={response.Code}, files={selection?.Paths.Count ?? 0}, mode={selection?.Mode}.");
		return selection;
	}

	private static Task<uint> GetVersionAsync(DBusConnection connection)
	{
		using var writer = connection.GetMessageWriter();
		writer.WriteMethodCallHeader(Service, DesktopPath, "org.freedesktop.DBus.Properties", "Get", "ss");
		writer.WriteString(FileChooser);
		writer.WriteString("version");
		return connection.CallMethodAsync(writer.CreateMessage(), static (message, _) =>
		{
			var reader = message.GetBodyReader();
			return reader.ReadVariantValue().GetUInt32();
		});
	}

	private static Task<ObjectPath> OpenFileAsync(DBusConnection connection, string parent, string title,
		Dictionary<string, VariantValue> options)
	{
		using var writer = connection.GetMessageWriter();
		writer.WriteMethodCallHeader(Service, DesktopPath, FileChooser, "OpenFile", "ssa{sv}");
		writer.WriteString(parent);
		writer.WriteString(title);
		writer.WriteDictionary(options);
		return connection.CallMethodAsync(writer.CreateMessage(), static (message, _) =>
		{
			var reader = message.GetBodyReader();
			return reader.ReadObjectPath();
		});
	}

	private sealed record PortalResponse(uint Code, Dictionary<string, VariantValue> Results);

	private static PortalResponse ReadResponse(Message message, object? state)
	{
		var reader = message.GetBodyReader();
		return new(reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
	}

	internal static NativeSampleImportSelection? ParseResponse(uint code, IReadOnlyDictionary<string, VariantValue> results)
	{
		if (code == 1)
			return null; // User cancellation is final, even with no result fields.
		if (code != 0)
			throw new InvalidOperationException($"The XDG FileChooser portal failed (response {code}).");
		if (!results.TryGetValue("uris", out var uris)
			|| uris.Type != VariantValueType.Array || uris.ItemType != VariantValueType.String
			|| uris.Count == 0)
			throw new InvalidOperationException("The XDG FileChooser portal returned no file URIs.");

		var paths = uris.GetArray<string>().Select(LocalPath).ToArray();
		return new(paths, ReadMode(results));
	}

	private static string LocalPath(string value)
	{
		if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || !uri.IsFile
			|| (uri.Host.Length != 0 && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
			|| uri.Query.Length != 0 || uri.Fragment.Length != 0
			|| !uri.AbsolutePath.StartsWith("/", StringComparison.Ordinal))
			throw new InvalidOperationException($"The portal returned a non-local file URI: '{value}'.");
		return uri.LocalPath;
	}

	private static SampleImportMode? ReadMode(IReadOnlyDictionary<string, VariantValue> results)
	{
		if (!results.TryGetValue("choices", out var choices) || choices.Type != VariantValueType.Array
			|| choices.ItemType != VariantValueType.Struct)
			return null;

		SampleImportMode? mode = null;
		bool seen = false;
		foreach (var choice in choices.GetArray<VariantValue>())
		{
			if (choice.Type != VariantValueType.Struct || choice.Count != 2
				|| choice.GetItem(0).Type != VariantValueType.String
				|| choice.GetItem(1).Type != VariantValueType.String)
				return null;
			if (choice.GetItem(0).GetString() != ModeChoiceId)
				continue;
			if (seen)
				return null; // Ambiguous action; keep paths and ask explicitly.
			seen = true;
			mode = choice.GetItem(1).GetString() switch
			{
				CopyChoice => SampleImportMode.Copy,
				LinkChoice => SampleImportMode.Link,
				_ => null,
			};
		}
		return mode;
	}
}
