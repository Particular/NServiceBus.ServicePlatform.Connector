using System.Text.Json;
using System.Text.Json.Serialization;
using NServiceBus.CustomChecks;
using NServiceBus.Features;
using NServiceBus.Installation;
using NServiceBus.MessageMutator;
using NServiceBus.Pipeline;

using NServiceBus.Configuration.AdvancedExtensibility;

var configuration = new EndpointConfiguration("TrimmedEndpoint");
string? startupDiagnostics = null;
configuration.CustomDiagnosticsWriter((diagnostics, _) =>
{
    startupDiagnostics = diagnostics;
    return Task.CompletedTask;
});
configuration.AssemblyScanner().Disable = true;
configuration.UseSerialization<SystemJsonSerializer>().Options(new JsonSerializerOptions
{
    TypeInfoResolver = TrimmedEndpointJsonContext.Default
});
// Unique per run so the platform queue checks below cannot see messages from an earlier or concurrent run.
var storageDirectory = Path.Combine(Path.GetTempPath(), "nservicebus-learning-trimmed", Guid.NewGuid().ToString("N"));
configuration.UseTransport<LearningTransport>().StorageDirectory(storageDirectory);
configuration.UsePersistence<LearningPersistence>();
// The learning saga persister serializes saga data with System.Text.Json; provide source-generated metadata for AOT.
configuration.GetSettings().Set("LearningSagaPersistence.SerializerOptions", new JsonSerializerOptions
{
    TypeInfoResolver = SagaDataJsonContext.Default
});

// Only send-only message types need explicit registration: types handled by AddHandler/AddSaga are
// registered by the generated code, and duplicating them here would mask failures in that automatic path.
// Duplicate registration must be harmless (first registration wins).
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<UnobtrusiveCommand>();
configuration.Conventions().DefiningCommandsAs(type =>
    type == typeof(UnobtrusiveCommand) ||
    (type != typeof(ICommand) && typeof(ICommand).IsAssignableFrom(type)));
configuration.EnableFeature<TrimmedScenarioFeature>();
configuration.EnableInstallers();
configuration.AddHandler<MyHandler>();
// Exercise the typed replacement APIs so their trimming-sensitive, annotated paths are covered.
configuration.RegisterMessageMutator(new ReplacesIncomingMessageInstance());
configuration.RegisterMessageMutator(new ReplacesOutgoingMessage());
configuration.AddSaga<OrderSaga>();
configuration.AddHandler<FailingHandler>();
configuration.AddCustomCheck<TrimmedScenarioCustomCheck>();
configuration.Recoverability()
    .Immediate(immediate => immediate.NumberOfRetries(0))
    .Delayed(delayed => delayed.NumberOfRetries(0));

// Parse exercises the connector's source-generated JSON metadata and TimeSpan converter.
var platformConnection = ServicePlatformConnectionConfiguration.Parse("""
    {
      "errorQueue": "myErrorQueue",
      "heartbeats": { "enabled": true, "heartbeatsQueue": "heartbeatsQueue", "frequency": "00:00:01", "timeToLive": "00:00:30" },
      "customChecks": { "enabled": true, "customChecksQueue": "customChecksQueue", "timeToLive": "00:00:30" },
      "messageAudit": { "enabled": true, "auditQueue": "myAuditQueue" },
      "sagaAudit": { "enabled": true, "sagaAuditQueue": "sagaAuditQueue" },
      "metrics": { "enabled": true, "metricsQueue": "metricsQueue", "interval": "00:00:01" }
    }
    """);
var connectionConfigurationParsed = platformConnection.Heartbeats.Frequency == TimeSpan.FromSeconds(1) &&
                                    platformConnection.CustomChecks.TimeToLive == TimeSpan.FromSeconds(30) &&
                                    platformConnection.Metrics.Interval == TimeSpan.FromSeconds(1);

configuration.ConnectToServicePlatform(platformConnection);

var endpoint = await Endpoint.Start(configuration);
IMessageSession session = endpoint;

// Generated handler path.
await session.SendLocal<MyCommand>(new MyCommand { SomeValue = "hello" });
await WaitFor(() => MyHandler.Invoked);

// Saga start + timeout path.
await session.SendLocal<StartOrderCommand>(new StartOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Started && OrderSaga.TimedOut);

// Saga handle path (correlated via OrderId).
await session.SendLocal<HandleOrderCommand>(new HandleOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Handled);

// Outgoing-only AddMessageType path: routing to a non-existent queue exercises metadata + serialization only.
await session.Send<OutgoingCommand>("NonExistentQueue", new OutgoingCommand { SomeValue = "outgoing" });

// Unobtrusive message type: AddMessageType was called before the convention was configured, proving that
// generated registration is evaluated against the finalized conventions in trimmed and AOT deployments.
await session.Send<UnobtrusiveCommand>("NonExistentQueue", new UnobtrusiveCommand { SomeValue = "unobtrusive" });

// The endpoint runs with assembly scanning disabled in a trimmed/AOT application, so strict registered-only
// message metadata mode must be active: sending an unregistered message type has to fail with an actionable
// error instead of being registered on demand.
var strictModeVerified = false;
try
{
    await session.SendLocal<UnregisteredMessage>(new UnregisteredMessage());
}
catch (Exception ex)
{
    strictModeVerified = ContainsStrictModeMessage(ex);
}

// With retries disabled, the failure moves the message to the error queue configured by the connector.
await session.SendLocal<FailingCommand>(new FailingCommand());

// Each scenario expects a header value in the learning transport metadata of a message sent to the configured queue.
(string Marker, string Queue, string ExpectedHeaderValue)[] platformScenarios =
[
    ("ERROR-QUEUE-SUCCESS", "myErrorQueue", "FailingCommand"),
    ("HEARTBEAT-SUCCESS", "heartbeatsQueue", "ServiceControl.Plugin.Heartbeat.Messages."),
    ("CUSTOM-CHECK-SUCCESS", "customChecksQueue", "ReportCustomCheckResult"),
    ("MESSAGE-AUDIT-SUCCESS", "myAuditQueue", "MyCommand"),
    ("SAGA-AUDIT-SUCCESS", "sagaAuditQueue", "SagaUpdatedMessage"),
    ("METRICS-SUCCESS", "metricsQueue", "NServiceBus.Metric.Type")
];
await WaitFor(() => platformScenarios.All(scenario => QueueHasMessage(storageDirectory, scenario.Queue, scenario.ExpectedHeaderValue)));

await endpoint.Stop();

var connectorScenariosVerified = connectionConfigurationParsed;
if (connectionConfigurationParsed)
{
    Console.WriteLine("CONNECTION-PARSE-SUCCESS");
}
else
{
    Console.Error.WriteLine("ServicePlatformConnectionConfiguration.Parse did not read the configured TimeSpan values.");
}

foreach (var (marker, queue, expectedHeaderValue) in platformScenarios)
{
    if (QueueHasMessage(storageDirectory, queue, expectedHeaderValue))
    {
        Console.WriteLine(marker);
    }
    else
    {
        Console.Error.WriteLine($"No message with '{expectedHeaderValue}' reached the '{queue}' queue configured by the connector.");
        connectorScenariosVerified = false;
    }
}

try
{
    Directory.Delete(storageDirectory, recursive: true);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    // best-effort cleanup
}

var startupDiagnosticsVerified = false;
if (startupDiagnostics is not null)
{
    using var diagnosticsDocument = JsonDocument.Parse(startupDiagnostics);
    var root = diagnosticsDocument.RootElement;
    startupDiagnosticsVerified = root.TryGetProperty("Endpoint", out _) &&
                                 root.TryGetProperty("Hosting", out _) &&
                                 root.TryGetProperty("Messages", out _) &&
                                 root.TryGetProperty(TrimmedScenarioFeature.DiagnosticsSectionName, out var featureDiagnostics) &&
                                 featureDiagnostics.TryGetProperty("FeatureConfigured", out var featureConfigured) &&
                                 featureConfigured.GetBoolean();
}

if (!MyHandler.Invoked)
{
    Console.Error.WriteLine("Handler was not invoked.");
    return 1;
}

if (!OrderSaga.Started || !OrderSaga.TimedOut || !OrderSaga.Handled)
{
    Console.Error.WriteLine($"SagaStarted={OrderSaga.Started} SagaTimedOut={OrderSaga.TimedOut} SagaHandled={OrderSaga.Handled}");
    return 2;
}

if (!strictModeVerified)
{
    Console.Error.WriteLine("Strict registered-only message metadata mode was not active.");
    return 3;
}

if (!startupDiagnosticsVerified)
{
    Console.Error.WriteLine("Startup diagnostics did not contain the expected Core and custom feature sections.");
    return 4;
}

if (!TrimmedScenarioInstaller.Invoked || !TrimmedScenarioBehavior.Invoked)
{
    Console.Error.WriteLine($"InstallerInvoked={TrimmedScenarioInstaller.Invoked} BehaviorInvoked={TrimmedScenarioBehavior.Invoked}");
    return 5;
}

if (!ReplacesIncomingMessageInstance.Replaced || !MyHandler.ReceivedReplacedInstance || !ReplacesOutgoingMessage.Replaced)
{
    Console.Error.WriteLine($"IncomingReplaced={ReplacesIncomingMessageInstance.Replaced} HandlerReceivedReplacedInstance={MyHandler.ReceivedReplacedInstance} OutgoingReplaced={ReplacesOutgoingMessage.Replaced}");
    return 6;
}

if (!connectorScenariosVerified)
{
    Console.Error.WriteLine("Not every Service Platform scenario configured by the connector was verified.");
    return 7;
}

Console.WriteLine("TRIM-VALIDATION-SUCCESS");
return 0;

static async Task WaitFor(Func<bool> condition, int iterations = 150)
{
    for (var i = 0; i < iterations && !condition(); i++)
    {
        await Task.Delay(100);
    }
}

static bool QueueHasMessage(string storageDirectory, string queue, string expectedHeaderValue)
{
    var queueDirectory = Path.Combine(storageDirectory, queue);
    return Directory.Exists(queueDirectory) && Directory.EnumerateFiles(queueDirectory, "*.metadata.txt")
        .Any(metadataFile => ReadMetadata(metadataFile).Contains(expectedHeaderValue, StringComparison.Ordinal));
}

// The transport can still be writing a metadata file while it is polled.
static string ReadMetadata(string metadataFile)
{
    try
    {
        return File.ReadAllText(metadataFile);
    }
    catch (IOException)
    {
        return string.Empty;
    }
}

static bool ContainsStrictModeMessage(Exception exception)
{
    for (var current = exception; current is not null; current = current.InnerException)
    {
        if (current.Message.Contains("strict registered-only message metadata mode"))
        {
            return true;
        }
    }

    return false;
}

[Handler]
public class MyHandler : IHandleMessages<MyCommand>
{
    public static bool Invoked;
    public static bool ReceivedReplacedInstance;

    public Task Handle(MyCommand message, IMessageHandlerContext context)
    {
        Invoked = true;
        ReceivedReplacedInstance = message.SomeValue == "replaced";
        return Task.CompletedTask;
    }
}

[Handler]
public class FailingHandler : IHandleMessages<FailingCommand>
{
    public Task Handle(FailingCommand message, IMessageHandlerContext context) =>
        throw new InvalidOperationException("Expected failure to exercise the error queue.");
}

public sealed class TrimmedScenarioCustomCheck() : CustomCheck("TrimmedScenarioCheck", "TrimmedEndpoint")
{
    public override Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default) => CheckResult.Pass;
}

public sealed class ReplacesIncomingMessageInstance : IMutateIncomingMessages
{
    public static bool Replaced;

    public Task MutateIncoming(MutateIncomingMessageContext context)
    {
        if (context.Message is MyCommand)
        {
            context.UpdateMessageInstance(new MyCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

public sealed class ReplacesOutgoingMessage : IMutateOutgoingMessages
{
    public static bool Replaced;

    public Task MutateOutgoing(MutateOutgoingMessageContext context)
    {
        if (context.OutgoingMessage is OutgoingCommand)
        {
            context.UpdateMessage(new OutgoingCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

[Saga]
public class OrderSaga : Saga<OrderSagaData>,
    IAmStartedByMessages<StartOrderCommand>,
    IHandleMessages<HandleOrderCommand>,
    IHandleTimeouts<OrderTimeout>
{
    public static bool Started;
    public static bool Handled;
    public static bool TimedOut;

    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<OrderSagaData> mapper)
    {
        mapper.MapSaga(s => s.OrderId)
            .ToMessage<StartOrderCommand>(m => m.OrderId)
            .ToMessage<HandleOrderCommand>(m => m.OrderId);
    }

    public Task Handle(StartOrderCommand message, IMessageHandlerContext context)
    {
        Started = true;
        return RequestTimeout<OrderTimeout>(context, TimeSpan.FromMilliseconds(300));
    }

    public Task Handle(HandleOrderCommand message, IMessageHandlerContext context)
    {
        Handled = true;
        return Task.CompletedTask;
    }

    public Task Timeout(OrderTimeout state, IMessageHandlerContext context)
    {
        TimedOut = true;
        return Task.CompletedTask;
    }
}

public class OrderSagaData : ContainSagaData
{
    public string OrderId { get; set; } = string.Empty;
}

public class StartOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class HandleOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class OrderTimeout : IMessage;

public class MyCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class OutgoingCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class FailingCommand : ICommand;

public class UnregisteredMessage : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class UnobtrusiveCommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public sealed class TrimmedScenarioFeature : Feature
{
    public const string DiagnosticsSectionName = "TrimmedScenario";

    protected override void Setup(FeatureConfigurationContext context)
    {
        context.AddInstaller<TrimmedScenarioInstaller>();
        context.Pipeline.Register("TrimmedScenarioBehavior", new TrimmedScenarioBehavior(), "Verifies a user-defined behavior under trimming and NativeAOT");
        context.Settings.AddStartupDiagnosticsSection(
            DiagnosticsSectionName,
            new TrimmedScenarioDiagnostics { FeatureConfigured = true },
            TrimmedScenarioJsonContext.Default.TrimmedScenarioDiagnostics);
    }
}

public sealed class TrimmedScenarioInstaller : INeedToInstallSomething
{
    public static bool Invoked;

    public Task Install(string identity, CancellationToken cancellationToken = default)
    {
        Invoked = true;
        return Task.CompletedTask;
    }
}

public sealed class TrimmedScenarioBehavior : Behavior<IOutgoingLogicalMessageContext>
{
    public static bool Invoked;

    public override Task Invoke(IOutgoingLogicalMessageContext context, Func<Task> next)
    {
        Invoked = true;
        return next();
    }
}

public sealed class TrimmedScenarioDiagnostics
{
    public bool FeatureConfigured { get; set; }
}

[JsonSerializable(typeof(MyCommand))]
[JsonSerializable(typeof(OutgoingCommand))]
[JsonSerializable(typeof(UnobtrusiveCommand))]
[JsonSerializable(typeof(UnregisteredMessage))]
[JsonSerializable(typeof(StartOrderCommand))]
[JsonSerializable(typeof(HandleOrderCommand))]
[JsonSerializable(typeof(OrderTimeout))]
[JsonSerializable(typeof(FailingCommand))]
public partial class TrimmedEndpointJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(TrimmedScenarioDiagnostics))]
public partial class TrimmedScenarioJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(OrderSagaData))]
public partial class SagaDataJsonContext : JsonSerializerContext
{
}