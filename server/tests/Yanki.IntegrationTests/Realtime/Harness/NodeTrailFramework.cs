using System.Reflection;
using System.Runtime.ExceptionServices;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Yanki.Testing;

/// <summary>
/// xUnit's own framework with one addition: every test that fails gets the log lines of the product nodes it started (and
/// of those its class and collection fixtures run) appended to its output, which lands in the result file (trx) the CI
/// job uploads. A cleanup failure (a test's, a class or collection fixture's disposal) has no output: the lines follow its
/// first exception message, which the runner writes into the job's log. A passing test is not touched. See
/// <see cref="NodeTrail"/> for how nodes are found and read.
/// </summary>
/// <remarks>
/// Why here: under xUnit 2 a host that is disposed cannot know whether its test failed, the node-owning test classes share
/// no base class or fixture, and the verdict is known only to the runner. The runner reports each test through one
/// message bus, on the test's own flow (a test's <c>TestStarting</c> and its verdict are queued from the same frame that
/// runs the test), so a bus that wraps xUnit's can open a scope at <c>TestStarting</c> and replace a <c>TestFailed</c>
/// with the same failure plus the nodes' lines. Nothing else of xUnit's behaviour changes.
/// </remarks>
public sealed class NodeTrailFramework : XunitTestFramework
{
    /// <summary>Creates the framework (the runner does, once for discovery and once for execution).</summary>
    public NodeTrailFramework(IMessageSink messageSink)
        : base(messageSink) => NodeTrail.Listen();

    /// <inheritdoc/>
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        /// <summary>
        /// As xUnit's own (which is <c>async void</c>: the runner waits for the assembly's finished message, not for this
        /// call), with the assembly runner that wraps the message bus.
        /// </summary>
        protected override void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions) =>
            _ = RunAsync(testCases.ToList(), executionMessageSink, executionOptions);

        /// <remarks>
        /// An exception here would, in xUnit's <c>async void</c>, end the test process, and the runner would fail the run at
        /// once. It is reported to the runner and then thrown again on the thread pool, which ends the process the same way:
        /// swallowed, it would leave the runner waiting for an assembly finished message that never comes.
        /// </remarks>
        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Reported to the runner, then thrown again as xUnit's own async void would.")]
        private async Task RunAsync(
            List<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            try
            {
                using var runner = new AssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
                await runner.RunAsync();
            }
            catch (Exception ex)
            {
                executionMessageSink.OnMessage(new ErrorMessage(testCases, ex));
                ExceptionDispatchInfo failure = ExceptionDispatchInfo.Capture(ex);
                ThreadPool.UnsafeQueueUserWorkItem(static state => ((ExceptionDispatchInfo)state!).Throw(), failure);
            }
        }
    }

    private sealed class AssemblyRunner(
        ITestAssembly testAssembly,
        IEnumerable<IXunitTestCase> testCases,
        IMessageSink diagnosticMessageSink,
        IMessageSink executionMessageSink,
        ITestFrameworkExecutionOptions executionOptions)
        : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
    {
        protected override IMessageBus CreateMessageBus() => new TrailBus(base.CreateMessageBus());
    }

    /// <summary>xUnit's bus, opening a scope per collection, class and test, and adding the nodes' lines to a failure.</summary>
    private sealed class TrailBus(IMessageBus inner) : IMessageBus
    {
        private const string Collection = "collection";
        private const string Class = "class";
        private const string Test = "test";

        public bool QueueMessage(IMessageSinkMessage message)
        {
            switch (message)
            {
                case ITestCollectionStarting:
                    NodeTrail.Enter(Collection);
                    break;
                case ITestClassStarting:
                    NodeTrail.Enter(Class);
                    break;
                case ITestStarting:
                    NodeTrail.Enter(Test);
                    break;
                case ITestFailed failed:
                    message = WithTrail(failed);
                    break;
                case ITestCleanupFailure failure:
                    message = WithTrail(failure, messages => new TestCleanupFailure(
                        failure.Test, failure.ExceptionTypes, messages, failure.StackTraces, failure.ExceptionParentIndices));
                    break;
                case ITestCaseCleanupFailure failure:
                    message = WithTrail(failure, messages => new TestCaseCleanupFailure(
                        failure.TestCase, failure.ExceptionTypes, messages, failure.StackTraces, failure.ExceptionParentIndices));
                    break;
                case ITestClassCleanupFailure failure:
                    message = WithTrail(failure, messages => new TestClassCleanupFailure(
                        failure.TestCases, failure.TestClass, failure.ExceptionTypes, messages, failure.StackTraces, failure.ExceptionParentIndices));
                    break;
                case ITestCollectionCleanupFailure failure:
                    message = WithTrail(failure, messages => new TestCollectionCleanupFailure(
                        failure.TestCases, failure.TestCollection, failure.ExceptionTypes, messages, failure.StackTraces, failure.ExceptionParentIndices));
                    break;
                case ITestFinished:
                    NodeTrail.Leave(Test);
                    break;
                case ITestClassFinished:
                    NodeTrail.Leave(Class);
                    break;
                case ITestCollectionFinished:
                    NodeTrail.Leave(Collection);
                    break;
            }

            return inner.QueueMessage(message);
        }

        public void Dispose() => inner.Dispose();

        private const string Title = "=== the log lines of the product nodes of this test, its class and its collection (NodeTrail) ===";

        private static IMessageSinkMessage WithTrail(ITestFailed failed)
        {
            List<string> lines = NodeTrail.Describe();
            if (lines.Count == 0)
            {
                return failed;
            }

            string output = failed.Output ?? string.Empty;
            if (output.Length > 0 && !output.EndsWith('\n'))
            {
                output += Environment.NewLine;
            }

            output += Title + Environment.NewLine + string.Join(Environment.NewLine, lines) + Environment.NewLine;
            return new TestFailed(
                failed.Test,
                failed.ExecutionTime,
                output,
                failed.ExceptionTypes,
                failed.Messages,
                failed.StackTraces,
                failed.ExceptionParentIndices);
        }

        /// <summary>
        /// A cleanup failure (a test's, or a class or collection fixture's disposal: a node that would not stop) has no
        /// output; the nodes' lines go after its first exception message, which the runner writes into the job's log.
        /// </summary>
        private static IMessageSinkMessage WithTrail(IFailureInformation failure, Func<string[], IMessageSinkMessage> rebuild)
        {
            List<string> lines = NodeTrail.Describe();
            if (lines.Count == 0 || failure.Messages is not { Length: > 0 } messages)
            {
                return (IMessageSinkMessage)failure;
            }

            string[] copy = [.. messages];
            copy[0] = copy[0] + Environment.NewLine + Title + Environment.NewLine + string.Join(Environment.NewLine, lines);
            return rebuild(copy);
        }
    }
}
