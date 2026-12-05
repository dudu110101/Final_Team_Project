namespace VisionCell.InspectionAdmin.Models;

public enum InspectionState { IDLE, READY, CAPTURING, INSPECTING, REPORTING, COMPLETE, ERROR }

public sealed record InspectionTransition(
    DateTimeOffset OccurredAt, InspectionState From, InspectionState To, string Reason);
