namespace NServiceBus
{
    using System.Text.Json;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Contains configuration options for connection to the Particular Service Platform.
    /// </summary>
    public class ServicePlatformConnectionConfiguration
    {
        /// <summary>
        /// The transport queue to send failed messages to.
        /// </summary>
        public string ErrorQueue { get; set; }

        /// <summary>
        /// Configuration options for the Heartbeats feature.
        /// </summary>
        public ServicePlatformHeartbeatConfiguration Heartbeats { get; set; }

        /// <summary>
        /// Configuration options for the Custom Checks feature.
        /// </summary>
        public ServicePlatformCustomChecksConfiguration CustomChecks { get; set; }

        /// <summary>
        /// Configuration options for the Message Auditing feature.
        /// </summary>
        public ServicePlatformMessageAuditConfiguration MessageAudit { get; set; }

        /// <summary>
        /// Configuration options for the Saga Auditing feature.
        /// </summary>
        public ServicePlatformSagaAuditConfiguration SagaAudit { get; set; }

        /// <summary>
        /// Configuration options for the Metrics feature.
        /// </summary>
        public ServicePlatformMetricsConfiguration Metrics { get; set; }

        internal void ApplyTo(EndpointConfiguration endpointConfiguration)
        {
            if (string.IsNullOrWhiteSpace(ErrorQueue) == false)
            {
                endpointConfiguration.SendFailedMessagesTo(ErrorQueue);
            }

            Heartbeats?.ApplyTo(endpointConfiguration);
            CustomChecks?.ApplyTo(endpointConfiguration);
            SagaAudit?.ApplyTo(endpointConfiguration);
            MessageAudit?.ApplyTo(endpointConfiguration);
            Metrics?.ApplyTo(endpointConfiguration);
        }

        /// <summary>
        /// Creates a new <see cref="ServicePlatformConnectionConfiguration"/> from JSON produced by the Particular Service Platform.
        /// </summary>
        public static ServicePlatformConnectionConfiguration Parse(string jsonConfiguration)
        {
            return JsonSerializer.Deserialize(jsonConfiguration, ServicePlatformConnectionConfigurationJsonContext.Default.ServicePlatformConnectionConfiguration);
        }
    }

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, Converters = [typeof(JsonTimeSpanConverterFactory)])]
    [JsonSerializable(typeof(ServicePlatformConnectionConfiguration))]
    partial class ServicePlatformConnectionConfigurationJsonContext : JsonSerializerContext;
}