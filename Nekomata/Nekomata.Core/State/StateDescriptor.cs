namespace Nekomata.Core.State;

/// <summary>How a piece of state is stored. Only <see cref="LocalJsonFile"/> has shared infrastructure so far (A1.1).</summary>
public enum StateStorage
{
    LocalJsonFile, LocalFolder, DatabaseTable, SettingsKey, CredentialStore, InMemory,
    /// <summary>A family of marker files whose existence is the state (A1.2); the location is a pattern with <c>*</c> for the generated part.</summary>
    LocalMarkerFiles
}

/// <summary>The A1.0 state categories (docs/architecture/a1-0/state-register.json, field "category").</summary>
public enum StateCategory
{
    Unclassified,
    DurableOperational,
    UserPreferences,
    TransientExecution,
    DerivedCache,
    CredentialsAndSecrets,
    EvidenceAndAudit,
    PersonalData,
    LegacyOrObsolete,
    GeneratedDocuments
}

public enum StateSensitivity { Unclassified, Internal, Business, StaffPersonalData, HrConfidential, Secret, OwnerPersonal }

public enum StateOwnership { Unclassified, Work, Personal }

/// <summary>Whether the state may be copied off this PC by Guardian's own backup. <see cref="Undeclared"/> is a coverage warning.</summary>
public enum StateBackupEligibility { Undeclared, Eligible, Excluded }

/// <summary>Whether the state is shared with the web app. <see cref="Undeclared"/> is a coverage warning.</summary>
public enum StateSyncEligibility { Undeclared, None, WebReadOnly, WebTwoWay }

public enum StateRecoverability { Unknown, Rebuildable, FromBackup, NotRecoverable }

/// <summary>What happens when existing state can't be read.</summary>
public enum StateCorruptionPolicy
{
    Undeclared,
    /// <summary>Keep the file untouched, copy it to quarantine, report it once, refuse ordinary saves until it is recovered.</summary>
    QuarantineAndBlock,
    /// <summary>Only the file's existence is meaningful; its content is never interpreted, so it can't be "corrupt" (marker files).</summary>
    ExistenceOnly
}

/// <summary>
/// One registered piece of state: who owns it, where it lives, how sensitive it is and which policies apply. Pure data:
/// no business logic. <see cref="RegisterEntry"/> names the A1.0 register entry when it differs from the location (a
/// family entry such as <c>{name}.json</c>), or <see cref="IntroducedAfterA10"/>. <see cref="Location"/> is relative to the store's root (for local files, %LOCALAPPDATA%\Nekomata).
/// </summary>
public sealed record StateDescriptor(
    string Id,
    string Domain,
    StateStorage Storage,
    string Location,
    int SchemaVersion,
    StateCategory Category,
    StateSensitivity Sensitivity,
    StateOwnership Ownership,
    StateBackupEligibility Backup,
    StateSyncEligibility Sync,
    StateRecoverability Recoverability,
    StateCorruptionPolicy CorruptionPolicy,
    string? RegisterEntry = null)
{
    /// <summary>Marks state introduced after the A1.0 inventory, which therefore has no entry in the A1.0 register.</summary>
    public const string IntroducedAfterA10 = "(introduced after A1.0)";
}
