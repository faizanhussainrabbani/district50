using District50.Contracts;

namespace District50.Silo.Models;

public sealed record DirectiveSubmissionBody(string Text);

public sealed record ResolveEscalationBody(EscalationStatus Decision, string? ResolutionJson = null);

public sealed record ChatReportBody(Guid MessageId, string ReporterUserId, string TargetUserId, string Reason);

public sealed record AuthSessionRequestBody(string ResidentId);

public sealed record DirectBarterBody(ResourceType RequestResource, int Quantity = 6);
