namespace Harbora.Domain.Common;

/// <summary>Coarse RBAC roles. Fine-grained project permissions layer on top via WorkspaceMember.</summary>
public enum SystemRole
{
    Owner = 0,    // full control, created at first-run setup
    Admin = 1,    // manage everything except billing/owner transfer
    Member = 2,   // developer: create/deploy/manage own apps, databases, routes, git
    Viewer = 3,   // read-only
    // Appended (value 4) so existing persisted values stay stable. Ops role: day-2 operations
    // (restart/stop/start apps, run backups) but NOT create/delete/deploy or platform management.
    Operator = 4
}

public enum WorkspaceRole
{
    Admin = 0,
    Member = 1,
    Viewer = 2,
    // Appended so persisted roles keep their meaning. Day-2 operations without deploy/create.
    Operator = 3
}

/// <summary>How an application is built/sourced.</summary>
/// <summary>
/// What a deployable unit is for. Everything that exists today is <see cref="Web"/>, which is why it
/// is 0 — the column backfills to the current behaviour without touching a single row's meaning.
/// </summary>
public enum ServiceKind
{
    /// <summary>Serves HTTP; can have domains and a public URL.</summary>
    Web = 0,
    /// <summary>Reachable only from inside the project's network — no domain, no public port.</summary>
    Private = 1,
    /// <summary>Long-running process with no inbound traffic.</summary>
    Worker = 2,
    /// <summary>Runs on a schedule and exits.</summary>
    Cron = 3,
    /// <summary>Runs once before a release is switched live; a failure keeps the current version.</summary>
    ReleaseTask = 4,
    /// <summary>Built to static files and served by the proxy.</summary>
    Static = 5
}

public enum AppSourceType
{
    GitRepository = 0,
    Dockerfile = 1,
    DockerCompose = 2,
    PrebuiltImage = 3,
    StaticSite = 4,
    Template = 5,
    // Appended (value 6) so existing persisted values stay stable. Source arrives by upload from a
    // developer's machine (`harbora deploy`) rather than being pulled by the server — the app is
    // created first and code is pushed to it afterwards, with no Git remote in between.
    Upload = 6,
    // Appended (value 7). The source is rows in this database: a function app's code is typed into
    // the panel, and publishing generates the whole build context from those rows. There is no
    // checkout, no upload and no third machine that has to be reachable.
    InlineCode = 7
}

public enum AppStatus
{
    Created = 0,
    Deploying = 1,
    Running = 2,
    Stopped = 3,
    Failed = 4,
    Crashed = 5
}

public enum DeploymentStatus
{
    Queued = 0,
    Building = 1,
    Pushing = 2,
    Deploying = 3,
    Succeeded = 4,
    Failed = 5,
    Cancelled = 6,
    RolledBack = 7,
    // Appended (value 8) so existing persisted values stay stable. Sits logically between
    // Deploying and Succeeded: the new container is up and being health-probed before cutover.
    HealthChecking = 8,

    /// <summary>
    /// Waiting on a second person (5.2, 2026-09 market-gaps round two, "approval gate on deploying
    /// to a protected environment"). Set instead of <see cref="Queued"/> when the target
    /// <c>Environment.IsProtected</c> — the deployment row exists and is visible in every list the
    /// moment it is requested, but no <c>Job</c> is enqueued for it and the engine never sees it
    /// until <c>DeploymentApproval.Decision</c> turns <c>Approved</c>. Deliberately excluded from
    /// <see cref="Harbora.Domain.Deployments.DeploymentStateMachine.InFlight"/> — see that class's
    /// own doc for why a restart must never treat a pending approval as stranded work to fail.
    /// Appended, never renumbered.
    /// </summary>
    PendingApproval = 9
}

public enum DeploymentTrigger
{
    Manual = 0,
    GitPush = 1,
    GitTag = 2,
    Webhook = 3,
    Cli = 4,
    Rollback = 5,
    Schedule = 6,
    /// <summary>Queued by the in-panel AI agent, from a plan the user approved (or remembered).</summary>
    Assistant = 7
}

public enum GitProviderType
{
    GitHub = 0,
    GitLab = 1,
    Gitea = 2,
    Bitbucket = 3,
    Custom = 4
}

public enum LogStream
{
    Build = 0,
    Runtime = 1,
    System = 2
}

public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4
}

public enum CertificateStatus
{
    Pending = 0,
    Issued = 1,
    Expired = 2,
    Failed = 3,
    Revoked = 4
}

public enum RouteType
{
    HostBased = 0,
    PathBased = 1,
    Redirect = 2
}

public enum ManagedServiceType
{
    PostgreSql = 0,
    MySql = 1,
    MariaDb = 2,
    Redis = 3,
    MongoDb = 4,

    // Message brokers. An environment that holds several apps and several databases usually holds
    // one of these too, and until now the only way to get one was to deploy it as an ordinary
    // application and wire it up by hand.
    //
    // They are managed services rather than templates for the same reason a database is: Harbora
    // generates the credentials, puts it on the environment's private network, and injects the
    // connection into whatever attaches to it.
    RabbitMq = 5,
    Nats = 6,

    // 4.2 (round-2 market-gaps plan): promoted off the one-click template gallery, where it had no
    // generated credentials, no attach-to-app and no backups. A single self-contained container, like
    // the two brokers above — but its one secret is a master key rather than a user/password pair:
    // every route needs it, and scoped keys are minted FROM it rather than issued by Harbora
    // separately (see ServiceCatalog's own entry for the attach-time decision this implies).
    Meilisearch = 7
}

public enum ServiceStatus
{
    Provisioning = 0,
    Running = 1,
    Stopped = 2,
    Failed = 3
}

/// <summary>
/// <b>These numbers are hashed and stored, not just stored.</b>
///
/// <para>
/// Enum wire values are frozen platform-wide, and this one has a second reason on top of the usual
/// column round-trip: <c>BackupRunIdentity.ExclusionKeyFor</c> hashes <c>(int)type</c> together with
/// the target reference, and the resulting <c>Guid</c> is persisted in <c>Job.ExclusiveWith</c> — the
/// value the queue compares to decide that two backups of one target must not run at the same time.
/// </para>
/// <para>
/// So inserting a member in the middle, or reordering these, does not merely mislabel existing rows.
/// It changes what every <c>Pending</c> backup job in the database is exclusive WITH: a queued row
/// keeps the key computed from the old number, the process that dequeues it computes the new one,
/// and the two no longer collide. The guard does not fail loudly — it stops matching, and two
/// snapshots of one target run beside each other, which is the failure the key exists to prevent.
/// Append only.
/// </para>
/// </summary>
public enum BackupType
{
    Database = 0,
    Volume = 1,
    AppConfig = 2,
    FullPlatform = 3,
    Service = 4,

    /// <summary>
    /// A PostgreSQL physical base backup (3.1, round-2 market-gaps plan) — <c>pg_basebackup</c>'s own
    /// tar output, not a logical dump. It exists to be the WAL-replay anchor point-in-time recovery
    /// replays forward from; a base backup on its own restores the instance as of the moment it was
    /// taken, exactly like <see cref="Database"/>/<see cref="Service"/> already do for a logical dump.
    /// Appended, for the same reason as the value above it — never renumber; see this enum's own
    /// class doc on why insertion or reordering silently breaks the job queue's exclusivity key.
    /// </summary>
    PostgresBaseBackup = 5
}

public enum BackupStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Expired = 4
}

public enum BackupDestinationType
{
    Local = 0,
    S3 = 1,
    /// <summary>Appended: existing rows keep the values they were stored with.</summary>
    Sftp = 2
}

public enum AlertChannel
{
    Email = 0,
    Telegram = 1,
    Discord = 2,
    Webhook = 3
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

/// <summary>The trigger that fired a notification; matched against an Alert's opt-in flags.</summary>
public enum AlertEvent
{
    DeployFailed = 0,
    AppCrashed = 1,
    SslExpiring = 2,
    DiskWarning = 3,
    BackupFailed = 4,
    Test = 5,
    /// <summary>Appended so existing persisted values keep their meaning.</summary>
    ThresholdBreached = 6,
    /// <summary>
    /// The balance is worth fewer than the workspace's chosen number of hours at what the last
    /// charged hour actually cost. Appended, for the same reason as the value above it.
    ///
    /// <para>
    /// Unlike its neighbours this one carries no per-rule opt-in flag on <c>Alert</c>, and that is a
    /// decision rather than an omission — see <c>NotificationService.Matches</c>, which says why.
    /// </para>
    /// </summary>
    LowBalance = 7,

    /// <summary>
    /// A managed database (or other backing service) failed to provision — <c>ManagedServiceEngine.
    /// ProvisionAsync</c>'s own catch block, the same place that now also writes
    /// <c>ManagedService.ErrorMessage</c>. Appended, for the same reason as the value above it.
    ///
    /// <para>
    /// Also carries no per-rule opt-in flag, and for a reason adjacent to <see cref="LowBalance"/>'s
    /// own: there is no existing checkbox this cleanly fits (it is not a deploy, not a backup, not a
    /// crash), and P4 — the sub-project that added this member — spends exactly one schema change on
    /// a reason column for <c>ManagedService</c> itself, not a second one on a sixth <c>Alert</c>
    /// checkbox nobody asked for yet. See <c>NotificationService.Matches</c> for where that is decided.
    /// </para>
    /// </summary>
    ServiceProvisionFailed = 8,

    /// <summary>
    /// An operator posted a platform-wide announcement at Warning severity or above (Sub-project 4,
    /// 2026-08-20 platform-options plan). Appended, for the same reason as the two above it.
    ///
    /// <para>
    /// Unlike every neighbour above it, this one is not composed from a machine-observed fact —
    /// <c>NotificationTemplateCatalog</c>'s case for it (in <c>Harbora.Infrastructure.Notifications</c>)
    /// reads the operator's own bilingual title and body straight off the fields the raise site hands
    /// over, rather than interpolating them into a platform-authored sentence.
    /// </para>
    ///
    /// <para>
    /// Carries no per-rule opt-in flag on <c>Alert</c> and never matches one — see
    /// <c>NotificationService.Matches</c> — so it never goes out over a workspace's own Telegram or
    /// webhook channel; it reaches people only through the in-app N3 path
    /// (<c>INotificationService.NotifyInAppOnlyAsync</c>), the same way the banner itself does not
    /// depend on anybody having configured a channel.
    /// </para>
    ///
    /// <para>
    /// Left off <c>NotificationEventClass.IsCritical</c>'s switch on purpose, so it falls to that
    /// class's own default of <c>true</c> — deliberate there, and the right answer here too: an
    /// operator posting at Warning severity chose to interrupt every reader, and a preference row
    /// quietly muting that is the same trap <c>NotificationEventClass</c>'s own doc warns about.
    /// </para>
    /// </summary>
    PlatformAnnouncement = 9,

    /// <summary>
    /// A workspace is approaching one or more of its plan's committed-capacity caps (apps, services,
    /// memory, CPU or disk) — C1, 2026-08-27 "warn before the refusal". Appended, for the same reason
    /// as the members above it.
    ///
    /// <para>
    /// Carries its own per-rule opt-in flag, <c>Alert.OnQuotaWarning</c>, the same shape as
    /// <see cref="DiskWarning"/> rather than <see cref="ThresholdBreached"/>'s <c>AppId</c>+<c>Metric</c>
    /// shape: the condition this watches is workspace-wide capacity against a plan, not one
    /// application's own container metrics, so there is no single app for a rule to name. See
    /// <c>MetricsCollector.EvaluateQuotaWarningsAsync</c> for where it is computed — from
    /// <c>IQuotaService.GetUsageAsync</c>, the exact figures a refusal itself would use, never a second
    /// computation.
    /// </para>
    /// </summary>
    QuotaWarning = 10,

    /// <summary>
    /// A periodic outside-in HTTP probe of an app (2.1, 2026-09 market-gaps round two) did not get what
    /// it was configured to expect — wrong status, a missing body match, a refused connection, or a
    /// timeout. Appended, for the same reason as the members above it.
    ///
    /// <para>
    /// Carries its own per-rule opt-in flag, <c>Alert.OnUptimeCheckFailed</c>, the same shape as
    /// <see cref="AppCrashed"/>/<see cref="DiskWarning"/> rather than <see cref="ThresholdBreached"/>'s
    /// <c>AppId</c>+<c>Metric</c> shape: this condition is raised per app, by name, the moment a probe
    /// fails — there is no percentage line to configure, and every rule opted in hears about every
    /// app's failing probe the same way every disk-warning rule already hears about every node's disk.
    /// </para>
    ///
    /// <para>
    /// <c>UptimeCheckOutcome.CouldNotRun</c> (<c>Harbora.Domain.Monitoring</c>) deliberately does
    /// <em>not</em> raise or clear this condition — a probe that never got to ask the question is not
    /// evidence the app answered wrongly, and treating it as one would either open a false incident on
    /// a checker hiccup or silently resolve a real, still-standing one. See
    /// <c>Harbora.Infrastructure.Monitoring.UptimeChecker</c> for where that is decided.
    /// </para>
    /// </summary>
    UptimeCheckFailed = 11,

    /// <summary>
    /// A deploy to a protected environment is waiting on a second person (5.2, 2026-09 market-gaps
    /// round two). Appended, for the same reason as the members above it.
    ///
    /// <para>
    /// Carries no per-rule opt-in flag and matches every rule unconditionally — see
    /// <c>NotificationService.Matches</c> — for the same reasoning as
    /// <see cref="ServiceProvisionFailed"/>: there is no existing checkbox this cleanly fits, and a
    /// pending approval nobody was told about is a deploy that silently never happens, which is
    /// worse than one more line in an inbox nobody muted on purpose.
    /// </para>
    /// </summary>
    DeploymentPendingApproval = 12,

    /// <summary>
    /// A mail domain proved its ownership and is now active: mailboxes can be created and its hourly
    /// charge has started. Usually found by the background verifier while nobody is watching the page,
    /// which is why it is worth a message. Appended, for the same reason as the members above it.
    /// Matches every rule, like <see cref="ServiceProvisionFailed"/>: no existing checkbox fits.
    /// </summary>
    MailDomainActivated = 13,

    /// <summary>
    /// An active mail domain lost a DNS record mail needs (MX, SPF or DKIM) that it had at the
    /// previous check — mail is now bouncing, going elsewhere, or landing in spam. A lookup that did
    /// not answer never raises it. Matches every rule, for the same reason as the member above.
    /// </summary>
    MailDomainDnsProblem = 14
}

/// <summary>
/// Which figure a per-application threshold watches. <see cref="CpuPercent"/> and
/// <see cref="MemoryPercent"/> are each a percentage of that application's own allocation rather than
/// of the host: an app is over its limit when it is over <em>its</em> limit, and a host-relative
/// figure would say nothing on a big server and everything on a small one.
/// </summary>
public enum AlertMetric
{
    CpuPercent = 0,
    MemoryPercent = 1,

    /// <summary>
    /// Appended, and the odd one out: a restart count has no allocation to be a percentage of, so
    /// <c>Alert.ThresholdPercent</c> is repurposed for this metric as a plain restart count and
    /// <c>Alert.SustainedMinutes</c> as the rolling window it is counted over — "more than N restarts
    /// in the last M minutes" rather than "held above N% for the whole of M minutes". See
    /// <c>MetricsCollector.EvaluateThresholdsAsync</c> for where that split actually happens.
    /// </summary>
    RestartRate = 2,

    /// <summary>
    /// C2 (2026-08-27 "the outage nobody sees coming"): how full an app's own volumes are against
    /// their configured <c>Volume.SizeLimitBytes</c>. Appended, and a second odd one out for a
    /// different reason than <see cref="RestartRate"/>: <c>Volume.StorageBytes</c> is a periodic
    /// measurement (<c>StorageMeasurer</c>), not a live per-tick sample the way <c>cpu.percent</c>/
    /// <c>mem.used</c> are, so there is no time series for it to hold above a line across — see
    /// <c>MetricsCollector.EvaluateDiskThresholdsAsync</c>, a separate pass from
    /// <see cref="CpuPercent"/>/<see cref="MemoryPercent"/>'s own sample-window evaluation, where
    /// <c>Alert.SustainedMinutes</c> plays no part and the latest measurement decides the tick.
    /// Deliberately not the same figure as an <c>Alert.OnDiskWarning</c> rule: that one watches a
    /// server's own free space; this one watches one app's volumes against a cap the workspace itself
    /// set, and a server with acres of free disk can still host a volume that is completely full.
    /// </summary>
    DiskPercent = 3
}

/// <summary>
/// Which of the three ways an <c>AlertIncident</c> stopped firing (2026-08-16
/// monitoring-alerting spec §M4, decision 2 — no single one of the three is complete on its own).
/// </summary>
public enum IncidentClosedReason
{
    /// <summary>Whatever raised the condition observed it clear on its own — a threshold dropping
    /// back under the line, a crashed app coming back, disk freeing up, a certificate renewing.</summary>
    Resolved = 0,

    /// <summary>A person closed it by hand. The only way a deploy or backup failure ever closes:
    /// neither one "recovers" — the next deploy or backup succeeding is a different fact about a
    /// different attempt — so the fix, if there was one, happened somewhere this panel cannot see.</summary>
    Acknowledged = 1,

    /// <summary>Nobody touched it and nothing observed it clear, so the bounded backstop closed it
    /// rather than leaving it open for ever.</summary>
    Expired = 2
}

/// <summary>
/// What one <c>NotificationDelivery</c> row was for (N1, 2026-08-16 notification-system spec §5).
/// <see cref="AlertDispatch"/> is a matched <c>Alert</c> rule's channel; every other member is a
/// transactional message that used to be sent inline from a controller and now shares the same
/// durable row, retry and delivery log.
/// </summary>
public enum NotificationDeliveryPurpose
{
    /// <summary>A message handed to one matched <c>Alert</c> rule's channel.</summary>
    AlertDispatch = 0,

    /// <summary>
    /// The workspace has no alert rule at all for this event, so the message went to its admins by
    /// email instead of nowhere — closing §3's "way two" (nothing seeds an alert rule, so a workspace
    /// that never visited the alerts page hears nothing).
    /// </summary>
    NoRecipientFallback = 1,

    PasswordReset = 2,
    EmailVerification = 3,
    WorkspaceInvite = 4,
    PlatformInvite = 5,

    /// <summary>
    /// N5 (2026-08-16 notification-system spec, "noise control"): one member's own
    /// <c>NotificationPreference</c> resolved <see cref="NotificationChannel.Email"/> to
    /// <c>Immediate</c> for one event — distinct from <see cref="NoRecipientFallback"/>, which fires
    /// only when a workspace has no alert rule at all and pages every admin; this fires because one
    /// person asked to be told this way, whether or not a rule exists.
    /// </summary>
    PersonalPreference = 6,

    /// <summary>
    /// N5: several <c>NotificationDigestEntry</c> rows folded into one email by
    /// <c>NotificationDigestRunner</c>. The rendered content already carries everything that was
    /// digested; the entries themselves only point back at this row (see
    /// <c>NotificationDigestEntry.DeliveryId</c>).
    /// </summary>
    PersonalDigest = 7,

    /// <summary>N5: the opt-in weekly summary.</summary>
    WeeklyReport = 8
}

/// <summary>
/// What happened to one <c>NotificationDelivery</c> row. Persisted by value — never renumber.
/// </summary>
public enum NotificationDeliveryStatus
{
    /// <summary>Queued; not yet attempted, or waiting out a retry backoff.</summary>
    Pending = 0,

    /// <summary>The channel accepted it.</summary>
    Sent = 1,

    /// <summary>Every attempt this kind of work is allowed was refused, or the refusal was terminal.</summary>
    Failed = 2,

    /// <summary>
    /// Never attempted because there was nowhere to send it — no SMTP configured, most commonly.
    /// Distinct from <see cref="Failed"/>: a channel that refused a real attempt is a different fact
    /// from one that was never asked, and doc 09 §6 asks for this to never look like an exception.
    /// </summary>
    Suppressed = 3
}

public enum ServerStatus
{
    Unknown = 0,
    Online = 1,
    Offline = 2,
    Degraded = 3
}

/// <summary>
/// The two channels a person's own <c>NotificationPreference</c> can address (N5, 2026-08-16
/// notification-system spec, "noise control"). Deliberately not <see cref="AlertChannel"/>:
/// Telegram/Discord/Webhook stay workspace-level integrations nobody sets a personal preference for
/// (doc 09 §3 — "Telegram/Discord/Webhook remain workspace-level integrations"), so a preference row
/// only ever names one of these two.
/// </summary>
public enum NotificationChannel
{
    /// <summary>The <c>UserNotification</c> row N3 already writes for every member.</summary>
    InApp = 0,

    /// <summary>A personal email — on top of, not instead of, any workspace Alert-rule email.</summary>
    Email = 1
}

/// <summary>
/// What a person asked to happen to one (event type, channel) pair. Persisted by value — never
/// renumber.
/// </summary>
public enum NotificationPreferenceMode
{
    /// <summary>Delivered the moment the event happens.</summary>
    Immediate = 0,

    /// <summary>
    /// Held and folded into this person's next digest email rather than sent on its own. Only a legal
    /// choice for <see cref="NotificationChannel.Email"/> — see
    /// <c>NotificationPreferenceService.SetAsync</c> for why <see cref="NotificationChannel.InApp"/>
    /// never digests: there is no "later, bundled" reading experience distinct from the
    /// <c>/notifications</c> list a row already sits in the moment it is written.
    /// </summary>
    Digest = 1,

    /// <summary>
    /// Not delivered on this channel at all. Never a legal resolution for <b>every</b> channel of a
    /// critical event at once — see <c>NotificationEventClass.IsCritical</c> and
    /// <c>NotificationPreferenceRules.HasCriticalCoverage</c>: a customer may choose where their last
    /// warning before suspension goes, not whether it exists.
    /// </summary>
    Off = 2
}

public enum TokenType
{
    Api = 0,
    Cli = 1
}
