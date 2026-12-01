namespace Faithlife.Build;

/// <summary>
/// Tracks build lifecycle events and emits status reports to a <see cref="ProgramStatusWriter"/>.
/// </summary>
internal class BuildStatusWriter : IDisposable
{
	public static BuildStatusWriter Create(ProgramStatusWriter writer, IReadOnlyList<BuildTarget> allTargets, IReadOnlyList<string> targetNames, bool skipDependencies, bool isParallel, bool isDisabled)
	{
		if (isDisabled || !writer.IsEnabled)
			return s_disabled;

		var resolvedTargetNames = ResolveTargetNames(allTargets, targetNames);
		var buildLabel = $"Building {string.Join(", ", resolvedTargetNames)}";
		var totalActionTargetCount = CountPlannedActionTargets(allTargets, resolvedTargetNames, skipDependencies);

		return isParallel
			? new ParallelBuildStatusWriter(writer, buildLabel, totalActionTargetCount)
			: new ActiveBuildStatusWriter(writer, buildLabel, totalActionTargetCount);
	}

	public virtual Func<Task> WrapTarget(BuildTarget target) => target.RunAsync;

	public virtual void ReportBuildStarted()
	{
	}

	public virtual void ReportBuildSucceeded()
	{
	}

	public virtual void ReportBuildFailed(string? message = null)
	{
	}

	public virtual void Dispose()
	{
	}

	protected BuildStatusWriter()
	{
	}

	// matches Bullseye, which expands a requested name with no exact match to the only target it is a prefix of;
	// unknown and ambiguous names are left as is for Bullseye to reject
	private static List<string> ResolveTargetNames(IReadOnlyList<BuildTarget> allTargets, IReadOnlyList<string> requestedTargets)
	{
		var resolvedNames = new List<string>(requestedTargets.Count);

		foreach (var requestedName in requestedTargets)
		{
			var exactMatch = allTargets.FirstOrDefault(x => x.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase));
			if (exactMatch is not null)
			{
				resolvedNames.Add(exactMatch.Name);
				continue;
			}

			var prefixMatches = allTargets.Where(x => x.Name.StartsWith(requestedName, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
			resolvedNames.Add(prefixMatches.Count == 1 ? prefixMatches[0].Name : requestedName);
		}

		return resolvedNames;
	}

	private static int CountPlannedActionTargets(IReadOnlyList<BuildTarget> allTargets, IReadOnlyList<string> requestedTargets, bool skipDependencies)
	{
		var targetsByName = new Dictionary<string, BuildTarget>(StringComparer.OrdinalIgnoreCase);
		foreach (var target in allTargets)
			targetsByName.TryAdd(target.Name, target);

		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var actionCount = 0;

		void Visit(string name)
		{
			if (!visited.Add(name) || !targetsByName.TryGetValue(name, out var target))
				return;

			if (!skipDependencies)
			{
				foreach (var dependency in target.Dependencies)
					Visit(dependency);
			}

			if (target.HasActions)
				actionCount++;
		}

		foreach (var targetName in requestedTargets)
			Visit(targetName);

		return actionCount;
	}

	private class ActiveBuildStatusWriter : BuildStatusWriter
	{
		public ActiveBuildStatusWriter(ProgramStatusWriter writer, string buildLabel, int totalActionTargetCount)
		{
			Writer = writer;
			BuildLabel = buildLabel;
			m_completedLock = new();
			m_totalActionTargetCount = totalActionTargetCount;
			m_cancelCts = new CancellationTokenSource();
		}

		public override Func<Task> WrapTarget(BuildTarget target) =>
			target.HasActions ? () => RunTargetAsync(target) : target.RunAsync;

		public override void ReportBuildStarted()
		{
			m_cancelRegistration = m_cancelCts.Token.Register(OnCanceled);
			Console.CancelKeyPress += OnCancelKeyPress;
			m_isSubscribedToCancel = true;

			// a failed parallel build leaves per-target (id=...) error records, which the root report below doesn't replace
			Writer.Clear();
			Writer.ReportWorking(BuildLabel, GetProgress(0));
		}

		public override void ReportBuildSucceeded()
		{
			if (!m_cancelCts.IsCancellationRequested)
				OnBuildSucceeded();
		}

		public override void ReportBuildFailed(string? message = null)
		{
			if (!m_cancelCts.IsCancellationRequested)
				Writer.ReportError(message ?? (m_failedTargetName is not null ? $"Build failed: {m_failedTargetName}" : "Build failed"));
		}

		public override void Dispose()
		{
			if (m_isSubscribedToCancel)
			{
				Console.CancelKeyPress -= OnCancelKeyPress;
				m_isSubscribedToCancel = false;
			}

			m_cancelRegistration.Dispose();
			m_cancelCts.Dispose();
			base.Dispose();
		}

		protected ProgramStatusWriter Writer { get; }

		protected string BuildLabel { get; }

		protected int? GetProgress(int completedCount) =>
			m_totalActionTargetCount > 0 ? completedCount * 100 / m_totalActionTargetCount : null;

		protected virtual void OnTargetStarted(string targetName) =>
			Writer.ReportWorking($"Running {targetName}", GetProgress(m_completedActionTargetCount));

		protected virtual void OnTargetCompleted(string targetName, int completedCount)
		{
		}

		protected virtual void OnTargetFailed(string targetName, Exception exception)
		{
		}

		protected virtual void OnBuildSucceeded() =>
			Writer.ReportDone("Build succeeded");

		protected virtual void OnCanceled() =>
			Writer.ReportIdle();

		private async Task RunTargetAsync(BuildTarget target)
		{
			if (!m_cancelCts.IsCancellationRequested)
				OnTargetStarted(target.Name);

			try
			{
				await target.RunAsync().ConfigureAwait(false);
			}
			catch (Exception exception)
			{
				Interlocked.CompareExchange(ref m_failedTargetName, target.Name, null);
				if (!m_cancelCts.IsCancellationRequested)
					OnTargetFailed(target.Name, exception);
				throw;
			}

			// increment and report together so that parallel targets can't report progress out of order
			lock (m_completedLock)
			{
				var completedCount = ++m_completedActionTargetCount;
				if (!m_cancelCts.IsCancellationRequested)
					OnTargetCompleted(target.Name, completedCount);
			}
		}

		private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs eventArgs)
		{
			try
			{
				m_cancelCts.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
		}

		private readonly int m_totalActionTargetCount;
		private readonly CancellationTokenSource m_cancelCts;
		private readonly Lock m_completedLock;
		private CancellationTokenRegistration m_cancelRegistration;
		private bool m_isSubscribedToCancel;
		private int m_completedActionTargetCount;
		private string? m_failedTargetName;
	}

	private sealed class ParallelBuildStatusWriter : ActiveBuildStatusWriter
	{
		public ParallelBuildStatusWriter(ProgramStatusWriter writer, string buildLabel, int totalActionTargetCount)
			: base(writer, buildLabel, totalActionTargetCount)
		{
		}

		protected override void OnTargetStarted(string targetName) =>
			Writer.ReportWorking($"Running {targetName}", id: targetName, title: targetName);

		protected override void OnTargetCompleted(string targetName, int completedCount)
		{
			Writer.Clear(id: targetName);
			Writer.ReportWorking(BuildLabel, GetProgress(completedCount));
		}

		protected override void OnTargetFailed(string targetName, Exception exception)
		{
			var errorMessage = string.IsNullOrWhiteSpace(exception.Message) ? $"{targetName} failed" : $"{targetName} failed: {exception.Message}";
			Writer.ReportError(errorMessage, id: targetName, title: targetName);
		}

		protected override void OnBuildSucceeded()
		{
			Writer.Clear();
			base.OnBuildSucceeded();
		}

		protected override void OnCanceled()
		{
			Writer.Clear();
			base.OnCanceled();
		}
	}

	private static readonly BuildStatusWriter s_disabled = new();
}
