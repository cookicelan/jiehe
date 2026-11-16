using Jiehe.Algocade.Core;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Algocade;

// Stable exported identities, never match endpoints by their duplicate display names.
public static class WorkflowContract
{
    public const string Hash = "0dad7220fd0ecbed387dc0c571b21fd2fc5019d1737ff88d471363044f25d3bb";
    public const string Workflow = "捷和电机.workflow";
    public const string StartTrigger = "1a5bd3ed-4563-4e53-9660-bf0e108b6d34";
    public const string EndTrigger = "072bda1c-27ff-425a-8c92-99af8b7f8200";
    public const string Signal = "ecebf536-a594-4db6-a157-7d9d07fe8b9f";
    public const string SignalB = "2f0201ec-bde5-4d6d-aa3b-4deb1a90baa9";
    public const string ContinuousA = "cd409bd1-2c5e-4b0b-ba97-dc1bf7263e98";
    public const string ContinuousB = "d87a68ad-8fc8-407d-93ac-795aa5910878";
    public const string Original = "8f52b925-7904-46c6-b99c-da621afd048c";
    public const string OriginalB = "8c9d87e4-6cdc-41db-adb3-2af830a1859f";
    public const string Overlay = "2db00035-b83e-433f-b6a6-39a4783a1f5d";
    public const string OverlayB = "43518466-e523-478a-9668-38902a6d7687";
    public const string Passed = "a04accef-7b87-493c-b5d6-cbc306b9a539";
    public const string PassedB = "ba277b09-c01c-458f-88fc-2c0bc29ae7d4";
    // Four-endpoint compatibility probe remains available for isolated old regression tests.
    public static readonly string[] Endpoints = [Signal, Original, Overlay, Passed];
    public static readonly string[] ProductionEndpoints = [ContinuousA, ContinuousB, Signal, SignalB,
        Original, OriginalB, Overlay, OverlayB, Passed, PassedB];
    public static StationId Station(string endpoint) => endpoint switch
    {
        ContinuousA or Signal or Original or Overlay or Passed => StationId.A,
        ContinuousB or SignalB or OriginalB or OverlayB or PassedB => StationId.B,
        _ => throw new InvalidDataException("未配置的端点：" + endpoint)
    };
    public static bool IsTerminal(RunState state) => state is RunState.Succeeded or RunState.Stopped or RunState.Failed or RunState.Aborted;
}
