using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TicketManagement.DTOs.Common;
using TicketManagement.DTOs.Departments;
using TicketManagement.Services;

namespace TicketManagement.Controllers
{
    [Route("api/departments")]
    [ApiController]
    [Authorize]
    public class DepartmentsController(IDepartmentService departmentService) : ControllerBase
    {
        [HttpGet]
        public async Task<ActionResult<ApiResponse<List<DepartmentResponse>>>> GetAll(
            [FromQuery] bool includeInactive = false,
            CancellationToken ct = default
        )
        {
            // only admin can insepct inactive departments
            var allowInactive = includeInactive && User.IsInRole("Admin");
            var departments = await departmentService.GetAllAsync(allowInactive, ct);

            return Ok(ApiResponse<List<DepartmentResponse>>.Ok(departments));
        }


        [HttpGet("{id:int}")]
        public async Task<ActionResult<ApiResponse<DepartmentResponse>>> GetById(int id, CancellationToken ct)
        {
            var department = await departmentService.GetByIdAsync(id, ct);
            return Ok(ApiResponse<DepartmentResponse>.Ok(department));
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<ApiResponse<DepartmentResponse>>> Create(
            [FromBody] CreateDepartmentRequest request,
            CancellationToken ct)
        {
            var created = await departmentService.CreateAsync(request, ct);
            return CreatedAtAction(
                nameof(GetById),
                new { id = created.Id },
                ApiResponse<DepartmentResponse>.Ok(created, "Department created."));
        }

        [HttpPut("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<ApiResponse<DepartmentResponse>>> Update(
            int id,
            [FromBody] UpdateDepartmentRequest request,
            CancellationToken ct)
        {
            var updated = await departmentService.UpdateAsync(id, request, ct);
            return Ok(ApiResponse<DepartmentResponse>.Ok(updated, "Department updated."));
        }

        [HttpPatch("{id:int}/status")]
        [Authorize(Roles = "Admin")]
        public async Task<ActionResult<ApiResponse<DepartmentResponse>>> UpdateStatus(
            int id,
            [FromBody] UpdateDepartmentStatusRequest request,
            CancellationToken ct)
        {
            var updated = await departmentService.UpdateStatusAsync(id, request.IsActive, ct);
            return Ok(ApiResponse<DepartmentResponse>.Ok(updated, "Department status updated."));
        }
    }
}