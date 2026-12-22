using System;

namespace Tcs.Core.StateMachine;

/// <summary>
/// Thrown when a state transition or invariant rule from Test Run State Machine v0.4 is violated.
/// </summary>
public sealed class StateTransitionException : InvalidOperationException
{
    public StateTransitionException(
        string message,
        string entityType,
        string? invariantId = null)
        : base(message)
    {
        EntityType = entityType;
        InvariantId = invariantId;
    }

    public string EntityType { get; }

    public string? InvariantId { get; }
}
