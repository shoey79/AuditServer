using AuditViewer.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuditViewer.Controllers;

// ─────────────────────────────────────────────────────────────────────────────
// All endpoints in this application require:
//   1. Successful Windows Authentication (Kerberos / NTLM via IIS)
//   2. Membership of the group set in Authorization:AllowedGroup
//
// The FallbackPolicy in Program.cs enforces this globally.
// The [Authorize] attribute here makes the requirement explicit.
// ─────────────────────────────────────────────────────────────────────────────

[ApiController]
[Route("api/viewer")]
[Authorize(Policy = "AuditViewers")]
public class ViewerController : ControllerBase
{
    private readonly IAuditRepository _repo;
    private readonly ILogger<ViewerController> _log;
    private readonly string _viewerGroup;

    public ViewerController(
        IAuditRepository repo,
        ILogger<ViewerController> log,
        IConfiguration config)
    {
        _repo = repo;
        _log  = log;
        _viewerGroup = config["Authorization:AllowedGroup"] ?? string.Empty;
    }

    /// <summary>
    /// Returns the authenticated Windows username and group membership status.
    /// Called by the viewer page on load.
    /// A 200 response confirms the user is authenticated and in the group.
    /// A 401 means not authenticated.
    /// A 403 means authenticated but not in the configured viewer group.
    /// </summary>
    [HttpGet("whoami")]
    public IActionResult WhoAmI()
    {
        return Ok(new
        {
            User               = User.Identity?.Name,
            IsAuthenticated    = User.Identity?.IsAuthenticated,
            AuthenticationType = User.Identity?.AuthenticationType,
            IsAuthorised       = User.IsInRole(_viewerGroup),
            RequiredGroup      = _viewerGroup
        });
    }

    /// <summary>List serial epochs (newest first) for the viewer filter.</summary>
    [HttpGet("epochs")]
    public async Task<IActionResult> Epochs()
    {
        try { return Ok(await _repo.ListEpochsAsync()); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Epoch list failed for {User}", User.Identity?.Name);
            return StatusCode(500, new { error = "Epoch list failed. See server logs." });
        }
    }

    /// <summary>
    /// Search audit events. All parameters are optional and combinable.
    /// DateTimeFrom / DateTimeTo format: YYYY-MM-DD HH:MM:SS
    /// </summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search(
        [FromQuery] long?   eventId      = null,
        [FromQuery] long?   serial       = null,
        [FromQuery] string? type         = null,
        [FromQuery] string? initiator    = null,
        [FromQuery] string? description  = null,
        [FromQuery] string? metadata     = null,
        [FromQuery] int?    epochId      = null,
        [FromQuery] string? dateTimeFrom = null,
        [FromQuery] string? dateTimeTo   = null,
        [FromQuery] string  sortField    = "Serial",
        [FromQuery] bool    sortDesc     = true,
        [FromQuery] int     page         = 1,
        [FromQuery] int     pageSize     = 100)
    {
        try
        {
            var query = new SearchQuery(
                eventId, serial, type, initiator, description, metadata,
                epochId, dateTimeFrom, dateTimeTo,
                sortField, sortDesc,
                page, pageSize);

            var results = await _repo.SearchAsync(query);
            var list    = results.ToList();
            var total   = list.FirstOrDefault()?.TotalCount ?? 0;

            return Ok(new
            {
                Page       = page,
                PageSize   = pageSize,
                TotalCount = total,
                TotalPages = (int)Math.Ceiling(total / (double)pageSize),
                Data       = list
            });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Search failed for {User}",
                User.Identity?.Name);
            return StatusCode(500,
                new { error = "Search failed. See server logs." });
        }
    }
}
