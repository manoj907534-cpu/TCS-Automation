namespace Tcs.Core.Domain;

public enum ProjectStatus
{
    Active,
    Archived
}

public enum TcsDocumentStatus
{
    Active,
    Archived
}

public enum RevisionStatus
{
    Active,
    Retired
}

public enum ModuleType
{
    Hardware,
    Firmware,
    Software
}

public enum AdapterType
{
    Windows,
    EmbeddedLinuxQt,
    Web
}

public enum FailureContinuationPolicy
{
    Continue,
    Stop
}

public enum MappingConfidenceState
{
    Strong,
    Candidate,
    Unresolved,
    ManualConfirmed
}

public enum RunMappingResolutionDecision
{
    ManualConfirmed,
    Rejected
}

public enum ValidationResult
{
    Passed,
    Failed
}

public enum TestRunStatus
{
    Draft,
    ReadyForValidation,
    ValidationFailed,
    Ready,
    Running,
    Paused,
    Completed,
    Stopped,
    Interrupted
}

public enum TestRunOutcome
{
    Pass,
    Fail,
    Blocked,
    Partial,
    NotEvaluated
}

public enum ExecutionAttemptStatus
{
    NotExecuted,
    Executing,
    Pass,
    Fail,
    Blocked,
    Stopped,
    Interrupted
}

public enum ExecutionMode
{
    Automatic,
    Manual
}

public enum StepResultState
{
    NotExecuted,
    Pass,
    Fail,
    Blocked,
    Stopped,
    Interrupted
}

public enum FailureCategory
{
    TestFailure,
    AutomationFailure,
    MappingException,
    CommunicationFailure,
    ConfigurationFailure,
    EnvironmentFailure
}

public enum MappingGateAction
{
    Proceed,
    RequireEngineerConfirmation,
    BlockPreExecution
}
