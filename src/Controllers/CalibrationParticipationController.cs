using ESPresense.Services;
using Microsoft.AspNetCore.Mvc;

namespace ESPresense.Controllers;

[ApiController]
public class CalibrationParticipationController(CalibrationParticipationService service) : ControllerBase
{
    [HttpGet("api/state/calibration/participation")]
    public ActionResult<CalibrationParticipation> GetParticipation([FromQuery] string id)
    {
        try
        {
            return service.Get(id);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { ok = false, error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { ok = false, error = ex.Message });
        }
    }

    [HttpPut("api/state/calibration/participation")]
    public async Task<ActionResult<CalibrationParticipation>> SetParticipation([FromQuery] string id, [FromBody] bool enabled)
    {
        try
        {
            return await service.SetAsync(id, enabled);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { ok = false, error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { ok = false, error = ex.Message });
        }
    }
}
