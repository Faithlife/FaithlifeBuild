using System.Text;
using NUnit.Framework;

namespace Faithlife.Build.Tests;

internal sealed class ProgramStatusTests
{
	[SetUp]
	public void SetUp()
	{
		m_originalOut = Console.Out;
		m_originalError = Console.Error;
		Console.SetOut(TextWriter.Null);
		Console.SetError(TextWriter.Null);
	}

	[TearDown]
	public void TearDown()
	{
		Console.SetOut(m_originalOut);
		Console.SetError(m_originalError);
	}

	[Test]
	public void FormatsRootAndChildReports()
	{
		using var writer = new StringWriter();
		var status = new ProgramStatusWriter(writer);

		status.ReportWorking("Running build", progress: 42);
		status.ReportWorking("Running test", id: "unit/test:1", title: "unit/test:1");
		status.Clear("unit/test:1");
		status.ReportDone("Build succeeded");

		var expected = string.Concat(
			$"\e]7501;state=working:app=faithlife-build:progress=42:msg={Encode("Running build")}\e\\",
			$"\e]7501;state=working:id=unit-test-1:title={Encode("unit/test:1")}:msg={Encode("Running test")}\e\\",
			"\e]7501;state=clear:id=unit-test-1\e\\",
			$"\e]7501;state=done:app=faithlife-build:msg={Encode("Build succeeded")}\e\\");

		Assert.That(writer.ToString(), Is.EqualTo(expected));
	}

	[Test]
	public void SanitizesControlCharactersAndTruncatesUtf8Safely()
	{
		var encoded = ProgramStatusWriter.EncodeBase64Text("line1\r\n\tline2\0\e\u007f\u0085!", 2048);
		var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
		Assert.That(decoded, Is.EqualTo("line1 line2!"));

		// 3-byte UTF-8 character ('€') repeated 70 times = 210 bytes; truncating to 192 bytes must keep 64 complete chars (192 bytes).
		var multiByteEncoded = ProgramStatusWriter.EncodeBase64Text(new string('€', 70), 192);
		var multiByteBytes = Convert.FromBase64String(multiByteEncoded);
		Assert.That(multiByteBytes, Has.Length.LessThanOrEqualTo(192));
		Assert.That(Encoding.UTF8.GetString(multiByteBytes), Is.EqualTo(new string('€', 64)));

		// 3-byte UTF-8 character truncated at 10 bytes must back up to 9 bytes (3 complete chars).
		var boundaryEncoded = ProgramStatusWriter.EncodeBase64Text("€€€€", 10);
		var boundaryBytes = Convert.FromBase64String(boundaryEncoded);
		Assert.That(boundaryBytes, Has.Length.EqualTo(9));
		Assert.That(Encoding.UTF8.GetString(boundaryBytes), Is.EqualTo("€€€"));
	}

	[Test]
	public void SanitizesIdSegmentLength()
	{
		var longId = new string('a', 50);
		Assert.That(ProgramStatusWriter.SanitizeIdSegment(longId), Has.Length.EqualTo(32));
		Assert.That(ProgramStatusWriter.SanitizeIdSegment(""), Is.EqualTo("target"));
	}

	[Test]
	public async Task SequentialBuildEmitsWorkingProgressAndDone()
	{
		using var statusOutput = new StringWriter();
		var status = new ProgramStatusWriter(statusOutput);

		var exitCode = await BuildRunner.ExecuteAsync(
			["default"],
			build =>
			{
				build.Target("build").Does(() => { });
				build.Target("test").DependsOn("build").Does(() => { });
				build.Target("default").DependsOn("test");
			},
			status).ConfigureAwait(false);

		Assert.That(exitCode, Is.Zero);

		var expected = string.Concat(
			"\e]7501;state=clear\e\\",
			$"\e]7501;state=working:app=faithlife-build:progress=0:msg={Encode("Building default")}\e\\",
			$"\e]7501;state=working:app=faithlife-build:progress=0:msg={Encode("Running build")}\e\\",
			$"\e]7501;state=working:app=faithlife-build:progress=50:msg={Encode("Running test")}\e\\",
			$"\e]7501;state=done:app=faithlife-build:msg={Encode("Build succeeded")}\e\\");

		Assert.That(statusOutput.ToString(), Is.EqualTo(expected));
	}

	[Test]
	public async Task FailedTargetEmitsError()
	{
		using var statusOutput = new StringWriter();
		var status = new ProgramStatusWriter(statusOutput);

		var exitCode = await BuildRunner.ExecuteAsync(
			["test"],
			build =>
			{
				build.Target("test").Does(() => throw new BuildException("boom"));
			},
			status).ConfigureAwait(false);

		Assert.That(exitCode, Is.EqualTo(1));

		var output = statusOutput.ToString();
		Assert.That(output, Does.EndWith($"\e]7501;state=error:app=faithlife-build:msg={Encode("Build failed: test")}\e\\"));
	}

	[Test]
	public async Task ParallelBuildEmitsChildRecordsAndClearsOnCompletion()
	{
		using var statusOutput = new StringWriter();
		var status = new ProgramStatusWriter(statusOutput);

		var exitCode = await BuildRunner.ExecuteAsync(
			["all", "--parallel"],
			build =>
			{
				build.Target("one").Does(() => { });
				build.Target("two").Does(() => { });
				build.Target("all").DependsOn("one", "two");
			},
			status).ConfigureAwait(false);

		Assert.That(exitCode, Is.Zero);

		var output = statusOutput.ToString();
		Assert.That(output, Does.Contain($"\e]7501;state=working:id=one:title={Encode("one")}:msg={Encode("Running one")}\e\\"));
		Assert.That(output, Does.Contain($"\e]7501;state=working:id=two:title={Encode("two")}:msg={Encode("Running two")}\e\\"));
		Assert.That(output, Does.Contain("\e]7501;state=clear:id=one\e\\"));
		Assert.That(output, Does.Contain("\e]7501;state=clear:id=two\e\\"));
		Assert.That(output, Does.EndWith($"\e]7501;state=clear\e\\\e]7501;state=done:app=faithlife-build:msg={Encode("Build succeeded")}\e\\"));
	}

	[TestCase("--dry-run")]
	[TestCase("--show-tree")]
	[TestCase("--help")]
	public async Task NonExecutingFlagsDoNotEmitStatus(string flag)
	{
		using var statusOutput = new StringWriter();
		var status = new ProgramStatusWriter(statusOutput);

		var exitCode = await BuildRunner.ExecuteAsync(
			["build", flag],
			build =>
			{
				build.Target("build").Does(() => { });
			},
			status).ConfigureAwait(false);

		Assert.That(exitCode, Is.Zero);
		Assert.That(statusOutput.ToString(), Is.Empty);
	}

	private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

	private TextWriter m_originalOut = null!;
	private TextWriter m_originalError = null!;
}
