// pipeline-data.jsx — sample pipeline state grounded in the actual Herald
// codebase. Every logger / filter listed below has a concrete C# class in
// Herald.OSS (see Pipeline/, Filters/, Predicates/, and Addons/). The
// shapes here mirror the dashboard's runtime state + catalog payloads.

const PIPELINE = {
  name: "order-service",
  strategy: "FilterEarly",
  build: "3f8a2c1",
  reloadedAtMs: 12_000,
  edition: "Community",
  readOnly: false,
  configMatchesBinary: true,
  perSecond: 14_280,
};

// ── Kernel companions (fast path) ──────────────────────────────────────
// Companions live in Pipeline/Kernel/ (FastPathRedactor, FastPathSampler,
// FastPathEnricher, FastPathDynamicLevel, FastPathAsyncSink) and run on
// the producer thread before any chain logger sees the event.
const COMPANIONS = [
  {
    id: "fastRedaction",
    name: "FastPathRedactor",
    kind: "companion",
    icon: "redact",
    tier: "Community",
    customised: true,
    purpose: "Apply compiled redaction rules on the producer thread, before any chain logger sees the event.",
    cost: { lane: "Kernel", ns: 92, bytes: 0 },
    summary: "3 rules · masks tokens & PII",
    diff: [
      { k: "rules.count", from: "0", to: "3" },
    ],
    fields: [
      { id: "rulesNote", kind: "info", label: "Rules", value: "3 active CompiledRedactionRule entries" },
      { id: "previewSample", kind: "toggle", label: "Echo before/after to debug sink", value: false,
        help: "Tees a redacted-pair copy through CompositeFastPathDropper so you can verify mask placement." },
      { id: "failClosed", kind: "toggle", label: "Fail closed on regex error", value: true,
        help: "On regex throw, drop the event rather than emit unredacted text." },
    ],
  },
  {
    id: "fastSampling",
    name: "FastPathSampler",
    kind: "companion",
    icon: "sample",
    tier: "Community",
    customised: false,
    purpose: "Drop a fraction of events on the producer thread. Cheap; the chain never materialises the dropped ones.",
    cost: { lane: "Kernel", ns: 13, bytes: 0 },
    summary: "rate · 100% (no sampling)",
    fields: [
      { id: "sampleRate", kind: "number", label: "Sample rate", value: 1.0, min: 0, max: 1, step: 0.01,
        hint: "1.0 = keep all · 0.1 = keep 10%" },
      { id: "deterministic", kind: "toggle", label: "Deterministic (hash on traceId)", value: true,
        help: "Hash a context key so all events in a trace are kept/dropped together." },
    ],
  },
  {
    id: "fastEnrichment",
    name: "FastPathEnricher",
    kind: "companion",
    icon: "enrich",
    tier: "Community",
    customised: true,
    purpose: "Stamp every event with a static property bag — service name, environment, region.",
    cost: { lane: "Kernel", ns: 138, bytes: 136 },
    summary: "+ 4 static properties",
    diff: [
      { k: "properties", from: "[]", to: "[4 entries]" },
    ],
    fields: [
      { id: "props", kind: "list", label: "Static properties",
        value: [
          { name: "service.name", val: "billing-api" },
          { name: "deployment.env", val: "prod" },
          { name: "region", val: "eu-west-1" },
          { name: "build.sha", val: "3f8a2c1" },
        ],
        help: "Appended verbatim to every event the producer emits." },
    ],
  },
  {
    id: "fastDynamicLevel",
    name: "FastPathDynamicLevel",
    kind: "companion",
    icon: "dynlvl",
    tier: "Community",
    customised: false,
    purpose: "Read a per-thread or per-trace level override from ambient context before the chain runs.",
    cost: { lane: "Kernel", ns: 26, bytes: 0 },
    summary: "default · uses logger min level",
    fields: [
      // Level options use Serilog's six names — the set Herald.OSS seeds.
      // No "Info"/"Warn"/"Critical"/"Trace" shorthand: a selectable level
      // value must name a level the pipeline can actually produce.
      { id: "initialLevel", kind: "select", label: "Initial level", value: "Information",
        options: ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"] },
      { id: "sourceKey", kind: "text", label: "Override source key", value: "log.level.override",
        hint: "ambient-context key" },
    ],
  },
];

// ── Chain pipeline steps ────────────────────────────────────────────────
// EMPTY. Populated from the server's bootstrap JSON by pipeline-api.jsx.
// The SPA renders ONLY what's in the JSON (loggers + sinks).
const STEPS = [];
const SINKS = [];
const COMPILED_OUT = [];

// ── Catalog (left rail) ────────────────────────────────────────────────
// Loggers and Filter Templates — EMPTY.
// The SPA has ZERO knowledge of these. It discovers them from the server
// via GET /api/tenants/{t}/pipelines/{p}/components/catalog which returns
// every registered logger with a `linked` state computed from the
// pipeline's current chain. pipeline-api.jsx populates this global on boot.
const LOGGERS = [];

// Sink kinds — every package under Herald.Sinks/src. All ship as
// minimum_edition: Community per their CAPABILITY.yaml. Each carries the
// CAPABILITY's `category` so the rail can group them. The short `sub`
// text is the vendor / mechanism that distinguishes the sink.
const SINK_KINDS = [
  // ── observability (APM + log SaaS) ────────────────────────────────
  { id: "ApplicationInsightsHttp", name: "App Insights (HTTP)",  sub: "Azure · ingestion API",    icon: "http",   tier: "Community", domain: "observability" },
  { id: "ApplicationInsightsSdk",  name: "App Insights (SDK)",   sub: "Azure · TelemetryClient",  icon: "http",   tier: "Community", domain: "observability" },
  { id: "Axiom",                   name: "Axiom",                sub: "ingest token",             icon: "splunk", tier: "Community", domain: "observability" },
  { id: "BetterStack",             name: "BetterStack",          sub: "Logtail source token",     icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Coralogix",               name: "Coralogix",            sub: "team API key",             icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Datadog",                 name: "Datadog",              sub: "intake API key · tags",    icon: "splunk", tier: "Community", domain: "observability", installed: false },
  { id: "Dynatrace",               name: "Dynatrace",            sub: "log ingest API",           icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Elasticsearch",           name: "Elasticsearch",        sub: "_bulk endpoint",           icon: "elastic",tier: "Community", domain: "observability" },
  { id: "Honeycomb",               name: "Honeycomb",            sub: "events/v1",                icon: "elastic",tier: "Community", domain: "observability" },
  { id: "HttpJson",                name: "HTTP JSON",            sub: "POST JSON · generic",      icon: "http",   tier: "Community", domain: "observability" },
  { id: "Lightstep",               name: "Lightstep",            sub: "ServiceNow Cloud Obs",     icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Loggly",                  name: "Loggly",               sub: "bulk endpoint",            icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Loki",                    name: "Loki",                 sub: "Grafana · loki/api/v1",    icon: "loki",   tier: "Community", domain: "observability" },
  { id: "LogzIo",                  name: "Logz.io",              sub: "listener · token",         icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Mezmo",                   name: "Mezmo",                sub: "(LogDNA) · ingest",        icon: "splunk", tier: "Community", domain: "observability" },
  { id: "NewRelicLogs",            name: "New Relic Logs",       sub: "log API · license key",    icon: "splunk", tier: "Community", domain: "observability", installed: false },
  { id: "Otlp",                    name: "OTLP (HTTP)",          sub: "OpenTelemetry · proto",    icon: "http",   tier: "Community", domain: "observability" },
  { id: "OtlpGrpc",                name: "OTLP (gRPC)",          sub: "OpenTelemetry · gRPC",     icon: "http",   tier: "Community", domain: "observability" },
  { id: "Seq",                     name: "Seq",                  sub: "Datalust · /api/events",   icon: "splunk", tier: "Community", domain: "observability" },
  { id: "SignalFx",                name: "SignalFx",             sub: "Splunk Obs · v2",          icon: "splunk", tier: "Community", domain: "observability" },
  { id: "Splunk",                  name: "Splunk HEC",           sub: "HEC token",                icon: "splunk", tier: "Community", domain: "observability", installed: false },
  { id: "Stackify",                name: "Stackify",             sub: "Netreo · /Log/Save",       icon: "splunk", tier: "Community", domain: "observability" },
  { id: "SumoLogic",               name: "Sumo Logic",           sub: "collector URL",            icon: "splunk", tier: "Community", domain: "observability" },

  // ── alerting (errors + chat ops + paging) ─────────────────────────
  { id: "Airbrake",                name: "Airbrake",             sub: "error tracking",           icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Bugsnag",                 name: "Bugsnag",              sub: "error tracking",           icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Discord",                 name: "Discord",              sub: "webhook · chat",           icon: "console",tier: "Community", domain: "alerting" },
  { id: "ElmahIo",                 name: "Elmah.io",             sub: ".NET error logs",          icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Email",                   name: "Email",                sub: "SMTP",                     icon: "http",   tier: "Community", domain: "alerting" },
  { id: "Exceptionless",           name: "Exceptionless",        sub: "error tracking",           icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "GenericWebhook",          name: "Generic Webhook",      sub: "POST any JSON shape",      icon: "http",   tier: "Community", domain: "alerting" },
  { id: "Mattermost",              name: "Mattermost",           sub: "incoming webhook",         icon: "console",tier: "Community", domain: "alerting" },
  { id: "MicrosoftTeams",          name: "Microsoft Teams",      sub: "incoming webhook",         icon: "console",tier: "Community", domain: "alerting" },
  { id: "PagerDuty",               name: "PagerDuty",            sub: "events v2 · routing key",  icon: "warn",   tier: "Community", domain: "alerting", installed: false },
  { id: "Raygun",                  name: "Raygun",               sub: "error tracking",           icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Rollbar",                 name: "Rollbar",              sub: "error tracking",           icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Sentry",                  name: "Sentry",               sub: "events/exceptions",        icon: "warn",   tier: "Community", domain: "alerting" },
  { id: "Slack",                   name: "Slack",                sub: "incoming webhook",         icon: "console",tier: "Community", domain: "alerting" },
  { id: "Telegram",                name: "Telegram",             sub: "bot · sendMessage",        icon: "console",tier: "Community", domain: "alerting" },
  { id: "Twilio",                  name: "Twilio SMS",           sub: "messages API",             icon: "http",   tier: "Community", domain: "alerting" },

  // ── database ───────────────────────────────────────────────────────
  { id: "AzureCosmosDB",           name: "Azure Cosmos DB",      sub: "document",                 icon: "loki",   tier: "Community", domain: "database" },
  { id: "AzureTableStorage",       name: "Azure Table Storage",  sub: "wide-column",              icon: "loki",   tier: "Community", domain: "database" },
  { id: "BigQuery",                name: "BigQuery",             sub: "Google · insertAll",       icon: "loki",   tier: "Community", domain: "database", installed: false },
  { id: "Cassandra",               name: "Cassandra",            sub: "CQL · prepared",           icon: "loki",   tier: "Community", domain: "database" },
  { id: "ClickHouse",              name: "ClickHouse",           sub: "INSERT · column",          icon: "loki",   tier: "Community", domain: "database" },
  { id: "Couchbase",               name: "Couchbase",            sub: "document · KV",            icon: "loki",   tier: "Community", domain: "database" },
  { id: "CouchDB",                 name: "CouchDB",              sub: "_bulk_docs",               icon: "loki",   tier: "Community", domain: "database" },
  { id: "DynamoDB",                name: "DynamoDB",             sub: "AWS · BatchWriteItem",     icon: "loki",   tier: "Community", domain: "database" },
  { id: "InfluxDB",                name: "InfluxDB",             sub: "line protocol · v2",       icon: "loki",   tier: "Community", domain: "database" },
  { id: "MongoDB",                 name: "MongoDB",              sub: "collection · upsert",      icon: "loki",   tier: "Community", domain: "database" },
  { id: "MSSqlServer",             name: "SQL Server",           sub: "table · TVP",              icon: "loki",   tier: "Community", domain: "database" },
  { id: "MySQL",                   name: "MySQL",                sub: "INSERT · prepared",        icon: "loki",   tier: "Community", domain: "database" },
  { id: "PostgreSQL",              name: "PostgreSQL",           sub: "INSERT · prepared",        icon: "loki",   tier: "Community", domain: "database" },
  { id: "RavenDB",                 name: "RavenDB",              sub: "document · subscriptions", icon: "loki",   tier: "Community", domain: "database" },
  { id: "Redis",                   name: "Redis",                sub: "PUBLISH · channel",        icon: "loki",   tier: "Community", domain: "database" },
  { id: "RedisList",               name: "Redis List",           sub: "LPUSH · list",             icon: "loki",   tier: "Community", domain: "database" },
  { id: "Snowflake",               name: "Snowflake",            sub: "Snowpipe streaming",       icon: "loki",   tier: "Community", domain: "database" },
  { id: "SQLite",                  name: "SQLite",               sub: "embedded · INSERT",        icon: "loki",   tier: "Community", domain: "database" },
  { id: "TimescaleDB",             name: "TimescaleDB",          sub: "Postgres · hypertable",    icon: "loki",   tier: "Community", domain: "database" },

  // ── queue (message brokers + event streams) ───────────────────────
  { id: "AzureEventHub",           name: "Azure Event Hub",      sub: "event stream",             icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "AzureServiceBus",         name: "Azure Service Bus",    sub: "topic/queue",              icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "GoogleCloudPubSub",       name: "Cloud Pub/Sub",        sub: "Google · topic",           icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Kafka",                   name: "Kafka",                sub: "producer",                 icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Kinesis",                 name: "Kinesis Data Streams", sub: "AWS · PutRecords",         icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Mqtt",                    name: "MQTT",                 sub: "publish · QoS",            icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Nats",                    name: "NATS",                 sub: "subject · publish",        icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Pulsar",                  name: "Apache Pulsar",        sub: "producer · namespace",     icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "RabbitMQ",                name: "RabbitMQ",             sub: "exchange · routing key",   icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "Sqs",                     name: "Amazon SQS",           sub: "queue · SendMessageBatch", icon: "kafka",  tier: "Community", domain: "queue" },
  { id: "ZeroMQ",                  name: "ZeroMQ",               sub: "PUB · TCP",                icon: "kafka",  tier: "Community", domain: "queue" },

  // ── cloud (object storage + cloud-native log services) ────────────
  { id: "Aliyun",                  name: "Aliyun SLS",           sub: "Alibaba Cloud",            icon: "http",   tier: "Community", domain: "cloud" },
  { id: "AmazonS3",                name: "Amazon S3",            sub: "object · rolling key",     icon: "http",   tier: "Community", domain: "cloud" },
  { id: "AwsCloudWatch",           name: "AWS CloudWatch Logs",  sub: "log group · stream",       icon: "http",   tier: "Community", domain: "cloud" },
  { id: "AzureAnalytics",          name: "Azure Log Analytics",  sub: "HTTP Data Collector",      icon: "http",   tier: "Community", domain: "cloud" },
  { id: "AzureBlobStorage",        name: "Azure Blob Storage",   sub: "block · append blob",      icon: "http",   tier: "Community", domain: "cloud" },
  { id: "AzureLogAnalyticsDcr",    name: "Log Analytics (DCR)",  sub: "data collection rule",     icon: "http",   tier: "Community", domain: "cloud" },
  { id: "GoogleCloudLogging",      name: "Cloud Logging",        sub: "Google · entries.write",   icon: "http",   tier: "Community", domain: "cloud" },

  // ── io (local + network terminals) ────────────────────────────────
  { id: "File",                    name: "File",                 sub: "rolling · ndjson",         icon: "file",   tier: "Community", domain: "io" },
  { id: "TextWriter",              name: "TextWriter",           sub: "any TextWriter target",    icon: "file",   tier: "Community", domain: "io" },
  { id: "Syslog",                  name: "Syslog",               sub: "RFC 5424/3164 · UDP/TCP",  icon: "http",   tier: "Community", domain: "io" },
  { id: "TcpJsonLine",             name: "TCP JSON line",        sub: "newline-delimited",        icon: "http",   tier: "Community", domain: "io" },
  { id: "UdpJsonLine",             name: "UDP JSON line",        sub: "datagram · fire-and-forget",icon:"http",   tier: "Community", domain: "io" },

  // ── pipeline forwarders (log shippers) ────────────────────────────
  { id: "Fluentd",                 name: "Fluentd",              sub: "forward protocol",         icon: "pipe",   tier: "Community", domain: "pipeline" },
  { id: "Logstash",                name: "Logstash",             sub: "lumberjack/HTTP input",    icon: "pipe",   tier: "Community", domain: "pipeline" },
  { id: "Vector",                  name: "Vector",               sub: "Datadog · OSS shipper",    icon: "pipe",   tier: "Community", domain: "pipeline" },

  // ── diagnostics / testing ─────────────────────────────────────────
  { id: "Console",                 name: "Console",              sub: "stderr/stdout · color",    icon: "console",tier: "Community", domain: "diagnostics" },
  { id: "Debug",                   name: "Debug",                sub: "System.Diagnostics.Debug", icon: "edit",   tier: "Community", domain: "diagnostics" },
  { id: "Trace",                   name: "Trace",                sub: "System.Diagnostics.Trace", icon: "edit",   tier: "Community", domain: "diagnostics" },
  { id: "EventLog",                name: "Windows Event Log",    sub: "Application/System log",   icon: "file",   tier: "Community", domain: "diagnostics" },
  { id: "InMemory",                name: "InMemory",             sub: "test capture",             icon: "info",   tier: "Community", domain: "diagnostics" },
  { id: "XUnit",                   name: "xUnit",                sub: "ITestOutputHelper",        icon: "edit",   tier: "Community", domain: "diagnostics" },
  { id: "HelloWorld",              name: "HelloWorld",           sub: "scaffold example",         icon: "info",   tier: "Community", domain: "diagnostics" },

  // ── game engine consoles ──────────────────────────────────────────
  { id: "GodotConsole",            name: "Godot Console",        sub: "GD.Print · level color",   icon: "console",tier: "Community", domain: "game" },
  { id: "UnityConsole",            name: "Unity Console",        sub: "Debug.Log · level map",    icon: "console",tier: "Community", domain: "game" },

  // ── delivery decorators (wrap another sink) ───────────────────────
  { id: "Async",                   name: "Async (decorator)",    sub: "channel · drop strategy",  icon: "async",  tier: "Community", domain: "delivery" },
  { id: "PeriodicBatching",        name: "PeriodicBatching",     sub: "time-windowed flush",      icon: "batch",  tier: "Community", domain: "delivery" },

  // ── routing / analytics / search / misc ───────────────────────────
  { id: "Map",                     name: "Map (router)",         sub: "predicate → sink fan-out", icon: "fanout", tier: "Community", domain: "routing" },
  { id: "Parquet",                 name: "Parquet",              sub: "columnar · partitioned",   icon: "batch",  tier: "Community", domain: "analytics" },
  { id: "OpenSearch",              name: "OpenSearch",           sub: "_bulk · AWS-managed",      icon: "elastic",tier: "Community", domain: "search" },
  { id: "Graylog",                 name: "Graylog",              sub: "GELF input",               icon: "elastic",tier: "Community", domain: "infrastructure" },
];


// Authoritative known-sink → domain map. Used when a sink's own `domain`
// is missing (older configs, server payloads pre-domain). The catalog list
// above is the source of truth; this map is just an indexed view of it.
const SINK_KIND_DOMAINS = (() => {
  const m = Object.create(null);
  for (const k of SINK_KINDS) {
    m[k.id] = k.domain || "general";
    if (k.name && !m[k.name]) m[k.name] = k.domain || "general";
  }
  return m;
})();

// Resolve the domain for a configured sink. Priority:
//   1. The sink's own `domain` property (server-supplied or operator-edited)
//   2. The catalog map keyed by id or sinkKind
//   3. Fall back to "general"
function resolveSinkDomain(sink) {
  if (sink && sink.domain) return sink.domain;
  if (!sink) return "general";
  const hit = SINK_KIND_DOMAINS[sink.id] || SINK_KIND_DOMAINS[sink.sinkKind] || SINK_KIND_DOMAINS[sink.name];
  return hit || "general";
}

// Multi-tenant deployment flag — controls whether scope chips (global
// vs tenant) appear on sink cards. Single-tenant hosts hide them; the
// distinction only matters when there are peer tenants. Swap to a real
// principal lookup (or session-level config) when wiring to a backend.
window.MULTI_TENANT_DEPLOYMENT = true;

Object.assign(window, {
  PIPELINE, COMPANIONS, STEPS, SINKS, COMPILED_OUT,
  SINK_KINDS, LOGGERS,
  SINK_KIND_DOMAINS, resolveSinkDomain,
});
