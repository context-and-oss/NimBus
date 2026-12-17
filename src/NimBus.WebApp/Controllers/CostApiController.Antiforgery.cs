using Microsoft.AspNetCore.Mvc;

namespace NimBus.WebApp.ManagementApi;

/// <summary>
/// Manage → Cost. The NSwag-generated controller is partial, so the antiforgery requirement is
/// declared here: unsafe requests (<c>POST /api/v1/admin/cost/refresh</c>,
/// <c>PUT /api/v1/admin/cost/filter</c>) must carry the
/// <c>X-NimBus-CSRF</c> token for cookie sessions; GET is exempt.
/// </summary>
[AutoValidateAntiforgeryToken]
public partial class CostApiController;
