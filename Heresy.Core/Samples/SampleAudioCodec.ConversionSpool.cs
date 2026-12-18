using System;
using System.IO;

namespace Heresy.Core.Samples;

public static partial class SampleAudioCodec
{
	/// <summary>Seekable output for encoders whose final size isn't known.
	/// Promote once, based on encoded length, retaining the current position
	/// for native header backpatches. Ownership transfers only on success.</summary>
	private sealed class ConversionSpoolStream : Stream
	{
		private Stream? _storage = new MemoryStream();
		private Stream Storage => _storage ?? throw new ObjectDisposedException(nameof(ConversionSpoolStream));

		public override bool CanRead => _storage is not null;
		public override bool CanSeek => _storage is not null;
		public override bool CanWrite => _storage is not null;
		public override long Length => Storage.Length;
		public override long Position { get => Storage.Position; set => Storage.Position = value; }

		private void EnsureCapacity(long length)
		{
			if (length > int.MaxValue)
				throw new NotSupportedException("Converted audio exceeds the maximum Sample asset size.");
			if (length <= SampleConversionCandidate.MemoryThresholdBytes || Storage is not MemoryStream memory)
				return;
			var file = CreateTemporaryConversionFile();
			long position = memory.Position;
			try
			{
				memory.Position = 0;
				memory.CopyTo(file);
				file.Position = position;
			}
			catch
			{
				memory.Position = position;
				file.Dispose();
				throw;
			}
			_storage = file;
			memory.Dispose();
		}

		public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
		public override void Write(ReadOnlySpan<byte> buffer)
		{
			EnsureCapacity(checked(Position + buffer.Length));
			Storage.Write(buffer);
		}
		public override void WriteByte(byte value)
		{
			EnsureCapacity(checked(Position + 1));
			Storage.WriteByte(value);
		}
		public override void SetLength(long value)
		{
			EnsureCapacity(value);
			Storage.SetLength(value);
		}
		public override int Read(byte[] buffer, int offset, int count) => Storage.Read(buffer, offset, count);
		public override int Read(Span<byte> buffer) => Storage.Read(buffer);
		public override long Seek(long offset, SeekOrigin origin) => Storage.Seek(offset, origin);
		public override void Flush() => Storage.Flush();

		public Stream Detach()
		{
			var result = Storage;
			result.Flush();
			// Some encoders truncate after backpatching. Storage policy
			// is defined by the final size, not the high-water mark.
			if (result is FileStream && result.Length <= SampleConversionCandidate.MemoryThresholdBytes)
			{
				var memory = new MemoryStream((int)result.Length);
				try { result.Position = 0; result.CopyTo(memory); }
				catch { memory.Dispose(); throw; }
				result.Dispose();
				result = memory;
			}
			_storage = null;
			return result;
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				_storage?.Dispose();
				_storage = null;
			}
			base.Dispose(disposing);
		}
	}
}
