using ClosedXML.Excel;
using DemoMVC.Areas.Admin.Controllers;
using DemoMVC.Data;
using DemoMVC.Models;
using DemoMVC.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DemoMVC.Tests;

public sealed class StudentExcelServiceTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _context = null!;
    private StudentExcelService _service = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new ApplicationDbContext(options);
        await _context.Database.EnsureCreatedAsync();
        _context.Majors.Add(new Major
        {
            MajorCode = "CNTT",
            MajorName = "Công nghệ thông tin"
        });
        await _context.SaveChangesAsync();
        _service = new StudentExcelService(_context);
    }

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task TemplateAndExportUseBusinessColumnsOnly()
    {
        var templateBytes = _service.CreateTemplate();
        using var template = new XLWorkbook(new MemoryStream(templateBytes));
        Assert.Equal(
            new[]
            {
                "StudentCode", "Name", "EnrollmentYear", "TrainingSystem",
                "MajorCode", "DateOfBirth", "Address", "Email"
            },
            template.Worksheet("Students").Row(1).Cells(1, 8)
                .Select(cell => cell.GetString()));

        _context.Students.Add(CreateStudent("2821050001", "Nguyễn An"));
        await _context.SaveChangesAsync();

        var exportBytes = await _service.ExportAsync();
        using var export = new XLWorkbook(new MemoryStream(exportBytes));
        var worksheet = export.Worksheet("Students");
        Assert.Equal("2821050001", worksheet.Cell(2, 1).GetString());
        Assert.Equal("Nguyễn An", worksheet.Cell(2, 2).GetString());
        Assert.Equal("CNTT", worksheet.Cell(2, 5).GetString());
        Assert.Equal(new DateTime(2000, 1, 2), worksheet.Cell(2, 6).GetDateTime());
        Assert.Equal("student@example.com", worksheet.Cell(2, 8).GetString());
    }

    [Fact]
    public async Task PreviewReportsInvalidForeignKeyAndEmail()
    {
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Nguyễn An", "missing", "not-an-email"),
            new StudentRow("", "Thiếu mã", "CNTT", "missing-key@example.com"));
        workbook.Worksheet("Students").Cell(2, 4).Value = "22";
        workbook.Worksheet("Students").Cell(2, 6).Value = "not-a-date";
        using var stream = new MemoryStream(Save(workbook));

        var preview = await _service.PreviewAsync(stream, StudentExcelImportMode.Append);

        Assert.False(preview.CanImport);
        Assert.Equal(2, preview.ErrorRows);
        Assert.Contains("Mã ngành 'missing' không tồn tại.", preview.Rows[0].Errors);
        Assert.Contains("Email không hợp lệ.", preview.Rows[0].Errors);
        Assert.Contains("Hệ đào tạo chỉ nhận mã 20 hoặc 21.", preview.Rows[0].Errors);
        Assert.Contains(
            "Ngày sinh phải là ngày Excel hợp lệ hoặc có định dạng yyyy-MM-dd.",
            preview.Rows[0].Errors);
        Assert.Contains("Thiếu mã sinh viên.", preview.Rows[1].Errors);
    }

    [Fact]
    public async Task PreviewRejectsMalformedWorkbook()
    {
        using var stream = new MemoryStream("not an Excel workbook"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(
            () => _service.PreviewAsync(stream, StudentExcelImportMode.Append));
    }

    [Fact]
    public async Task AppendWithExistingKeyRejectsWholeImport()
    {
        _context.Students.Add(CreateStudent("2821050001", "Sinh viên hiện có"));
        await _context.SaveChangesAsync();
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Thay đổi không được lưu", "CNTT", "updated@example.com"),
            new StudentRow("2821050002", "Sinh viên mới", "CNTT", "new@example.com"));
        using var stream = new MemoryStream(Save(workbook));

        var result = await _service.ImportAsync(stream, StudentExcelImportMode.Append);

        Assert.False(result.Applied);
        Assert.Equal(1, result.Preview.ErrorRows);
        Assert.Equal(1, await _context.Students.CountAsync());
        Assert.Equal(
            "Sinh viên hiện có",
            (await _context.Students.SingleAsync()).Name);
    }

    [Fact]
    public async Task OverwriteUpdatesBusinessDataAndPreservesOwnerAndApproval()
    {
        _context.Set<ApplicationUser>().Add(new ApplicationUser
        {
            Id = "owner-id",
            UserName = "student-owner",
            NormalizedUserName = "STUDENT-OWNER",
            Email = "owner@example.com",
            NormalizedEmail = "OWNER@EXAMPLE.COM"
        });
        _context.Students.Add(new Student
        {
            StudentCode = "2821050001",
            Name = "Tên cũ",
            EnrollmentYear = 2028,
            TrainingSystem = "21",
            MajorCode = "CNTT",
            DateOfBirth = new DateTime(2000, 1, 2),
            Email = "old@example.com",
            UserId = "owner-id",
            IsApproved = false
        });
        await _context.SaveChangesAsync();
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Tên mới", "CNTT", "new@example.com"));
        using var stream = new MemoryStream(Save(workbook));

        var result = await _service.ImportAsync(stream, StudentExcelImportMode.Overwrite);

        var updated = await _context.Students.SingleAsync();
        Assert.True(result.Applied);
        Assert.Equal(0, result.AddedRows);
        Assert.Equal(1, result.UpdatedRows);
        Assert.Equal("Tên mới", updated.Name);
        Assert.Equal("owner-id", updated.UserId);
        Assert.False(updated.IsApproved);
        Assert.Equal(1, await _context.Set<ApplicationUser>().CountAsync());
    }

    [Fact]
    public async Task ImportAddsNewStudentWithoutIdentityLinkAndApprovesIt()
    {
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Nguyễn An", "CNTT", "an@example.com"));
        using var stream = new MemoryStream(Save(workbook));

        var result = await _service.ImportAsync(stream, StudentExcelImportMode.Append);

        var added = await _context.Students.SingleAsync();
        Assert.True(result.Applied);
        Assert.Equal(1, result.AddedRows);
        Assert.Null(added.UserId);
        Assert.True(added.IsApproved);
        Assert.Empty(await _context.Set<ApplicationUser>().ToListAsync());
    }

    [Fact]
    public async Task AdminActionsServeTemplateExportPreviewAndImport()
    {
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Nguyễn An", "CNTT", "an@example.com"));
        var workbookBytes = Save(workbook);
        var identityOptions = new DbContextOptionsBuilder<ApplicationIdentityDbContext>()
            .UseSqlite(_connection)
            .Options;
        await using var identityContext = new ApplicationIdentityDbContext(identityOptions);
        var controller = new AdminStudentController(
            _context,
            identityContext,
            new StudentCodeGenerator(_context),
            _service,
            NullLogger<AdminStudentController>.Instance);

        var template = Assert.IsType<FileContentResult>(controller.DownloadExcelTemplate());
        var export = Assert.IsType<FileContentResult>(
            await controller.ExportExcel(CancellationToken.None));
        var preview = Assert.IsType<OkObjectResult>(
            await controller.PreviewExcel(
                CreateFormFile(workbookBytes),
                "Append",
                CancellationToken.None));
        var import = Assert.IsType<OkObjectResult>(
            await controller.ImportExcel(
                CreateFormFile(workbookBytes),
                "Append",
                CancellationToken.None));

        Assert.EndsWith(".xlsx", template.FileDownloadName);
        Assert.EndsWith(".xlsx", export.FileDownloadName);
        Assert.IsType<StudentExcelImportPreview>(preview.Value);
        Assert.True(Assert.IsType<StudentExcelImportResult>(import.Value).Applied);
    }

    [Fact]
    public async Task DuplicateKeysWithinWorkbookRejectTheWholeImport()
    {
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Nguyễn An", "CNTT", "an@example.com"),
            new StudentRow("2821050001", "Trần Bình", "CNTT", "binh@example.com"));
        using var stream = new MemoryStream(Save(workbook));

        var result = await _service.ImportAsync(stream, StudentExcelImportMode.Overwrite);

        Assert.False(result.Applied);
        Assert.Equal(2, result.Preview.ErrorRows);
        Assert.Empty(await _context.Students.ToListAsync());
    }

    [Fact]
    public async Task DatabaseFailureRollsBackEveryImportedRow()
    {
        await _context.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER "RejectSecondImportedStudent"
            BEFORE INSERT ON "Students"
            FOR EACH ROW
            WHEN NEW."StudentCode" = '2821050002'
            BEGIN
                SELECT RAISE(ABORT, 'Simulated insert failure');
            END;
            """);
        using var workbook = CreateWorkbook(
            new StudentRow("2821050001", "Nguyễn An", "CNTT", "an@example.com"),
            new StudentRow("2821050002", "Trần Bình", "CNTT", "binh@example.com"));
        using var stream = new MemoryStream(Save(workbook));

        await Assert.ThrowsAsync<DbUpdateException>(
            () => _service.ImportAsync(stream, StudentExcelImportMode.Append));

        Assert.Empty(await _context.Students.ToListAsync());
    }

    private static Student CreateStudent(string code, string name)
    {
        return new Student
        {
            StudentCode = code,
            Name = name,
            EnrollmentYear = 2028,
            TrainingSystem = "21",
            MajorCode = "CNTT",
            DateOfBirth = new DateTime(2000, 1, 2),
            Email = "student@example.com"
        };
    }

    private static XLWorkbook CreateWorkbook(params StudentRow[] rows)
    {
        var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("Students");
        var headers = new[]
        {
            "StudentCode", "Name", "EnrollmentYear", "TrainingSystem",
            "MajorCode", "DateOfBirth", "Address", "Email"
        };
        for (var index = 0; index < headers.Length; index++)
        {
            worksheet.Cell(1, index + 1).Value = headers[index];
        }

        for (var index = 0; index < rows.Length; index++)
        {
            var rowNumber = index + 2;
            var row = rows[index];
            worksheet.Cell(rowNumber, 1).Value = row.StudentCode;
            worksheet.Cell(rowNumber, 2).Value = row.Name;
            worksheet.Cell(rowNumber, 3).Value = 2028;
            worksheet.Cell(rowNumber, 4).Value = "21";
            worksheet.Cell(rowNumber, 5).Value = row.MajorCode;
            worksheet.Cell(rowNumber, 6).Value = new DateTime(2000, 1, 2);
            worksheet.Cell(rowNumber, 7).Value = "Hà Nội";
            worksheet.Cell(rowNumber, 8).Value = row.Email;
        }

        return workbook;
    }

    private static byte[] Save(XLWorkbook workbook)
    {
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static IFormFile CreateFormFile(byte[] workbookBytes)
    {
        var stream = new MemoryStream(workbookBytes);
        return new FormFile(stream, 0, workbookBytes.Length, "file", "students.xlsx");
    }

    private sealed record StudentRow(
        string StudentCode,
        string Name,
        string MajorCode,
        string Email);
}
