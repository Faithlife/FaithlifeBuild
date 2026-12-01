using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Faithlife.Build;

/// <summary>
/// Emits terminal status reports using the Program Status Protocol (OSC 7501).
/// </summary>
internal sealed class ProgramStatusWriter
{
	public static ProgramStatusWriter CreateDefault() =>
		new(ShouldEmit() ? Console.Out : null);

	public ProgramStatusWriter(TextWriter? writer)
	{
		m_writer = writer;
	}

	public bool IsEnabled => m_writer is not null;

	public void ReportWorking(string message, int? progress = null, string? id = null, string? title = null) =>
		WriteReport("working", message, progress, id, title);

	public void ReportDone(string message) =>
		WriteReport("done", message, progress: null, id: null, title: null);

	public void ReportError(string message, string? id = null, string? title = null) =>
		WriteReport("error", message, progress: null, id, title);

	public void ReportIdle() =>
		WriteReport("idle", message: null, progress: null, id: null, title: null);

	public void Clear(string? id = null) =>
		WriteReport("clear", message: null, progress: null, id, title: null);

	internal static string SanitizeIdSegment(string segment) =>
		string.IsNullOrEmpty(segment)
			? "target"
			: string.Create(Math.Min(segment.Length, c_maxIdSegmentLength), segment, static (span, src) =>
			{
				for (var i = 0; i < span.Length; i++)
				{
					var ch = src[i];
					span[i] = char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '+' or '-' ? ch : '-';
				}
			});

	internal static string EncodeBase64Text(string text, int maxDecodedBytes)
	{
		if (string.IsNullOrEmpty(text) || maxDecodedBytes <= 0)
			return "";

		var bufferSize = GetUtf8BufferSize(text.Length, maxDecodedBytes);
		Span<byte> utf8Buffer = bufferSize <= c_maxMessageBytes ? stackalloc byte[bufferSize] : new byte[bufferSize];
		var length = EncodeSanitizedUtf8(text, utf8Buffer);
		return length == 0 ? "" : Convert.ToBase64String(utf8Buffer[..length]);
	}

	private static bool ShouldEmit() =>
		!Console.IsOutputRedirected &&
		!string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase) &&
		string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) &&
		string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TF_BUILD"));

	private static int GetUtf8BufferSize(int charCount, int maxDecodedBytes) =>
		charCount < maxDecodedBytes
			? Math.Min(Encoding.UTF8.GetMaxByteCount(charCount), maxDecodedBytes)
			: maxDecodedBytes;

	private static int EncodeSanitizedUtf8(ReadOnlySpan<char> text, Span<byte> destination)
	{
		var bytesWritten = 0;
		var trimmedLength = 0;
		var pendingSpace = false;
		var previousWasSpace = false;

		foreach (var rune in text.EnumerateRunes())
		{
			if (bytesWritten == 0 && (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)))
				continue;

			if (rune.Value is '\r' or '\n' or '\t')
			{
				if (!previousWasSpace)
				{
					pendingSpace = true;
					previousWasSpace = true;
				}
				continue;
			}

			if (Rune.IsControl(rune))
				continue;

			if (pendingSpace && rune.Value == ' ')
				pendingSpace = false;

			var extraSpace = pendingSpace ? 1 : 0;
			if (bytesWritten + extraSpace + rune.Utf8SequenceLength > destination.Length)
				break;

			if (pendingSpace)
			{
				destination[bytesWritten++] = (byte) ' ';
				pendingSpace = false;
			}

			bytesWritten += rune.EncodeToUtf8(destination[bytesWritten..]);
			previousWasSpace = rune.Value == ' ';
			if (!Rune.IsWhiteSpace(rune))
				trimmedLength = bytesWritten;
		}

		return trimmedLength;
	}

	private void WriteReport(string state, string? message, int? progress, string? id, string? title)
	{
		if (m_writer is null)
			return;

		var sb = new StringBuilder();
		sb.Append("\e]7501;state=").Append(state);

		if (id is not null)
			sb.Append(":id=").Append(SanitizeIdSegment(id));
		else if (state != "clear")
			sb.Append(":app=").Append(c_appName);

		if (progress is int value)
			sb.Append(CultureInfo.InvariantCulture, $":progress={Math.Clamp(value, 0, 100)}");

		AppendEncoded("title", title, c_maxTitleBytes);
		AppendEncoded("msg", message, c_maxMessageBytes);
		sb.Append("\e\\");

		lock (m_lock)
		{
			m_writer.Write(sb.ToString());
			m_writer.Flush();
		}

		void AppendEncoded(string key, string? value, int maxBytes)
		{
			if (string.IsNullOrEmpty(value))
				return;

			Span<byte> utf8Buffer = stackalloc byte[GetUtf8BufferSize(value.Length, maxBytes)];
			var utf8Length = EncodeSanitizedUtf8(value, utf8Buffer);
			if (utf8Length == 0)
				return;

			Span<char> base64Buffer = stackalloc char[Base64.GetMaxEncodedToUtf8Length(utf8Length)];
			if (Convert.TryToBase64Chars(utf8Buffer[..utf8Length], base64Buffer, out var charsWritten))
				sb.Append(':').Append(key).Append('=').Append(base64Buffer[..charsWritten]);
		}
	}

	private const string c_appName = "faithlife-build";
	private const int c_maxIdSegmentLength = 32;
	private const int c_maxTitleBytes = 192;
	private const int c_maxMessageBytes = 2048;

	private readonly Lock m_lock = new();
	private readonly TextWriter? m_writer;
}
