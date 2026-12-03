using System.ComponentModel.DataAnnotations;
using System.Globalization;
using DemoMVC.Data;
using DemoMVC.Models;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace DemoMVC.Services;

public sealed class StudentExcelService
{
    private const int MaximumImportRows = 5000;
    private static readonly string[] Headers =
    [
        "StudentCode",
        "Name",
        "EnrollmentYear",
        "TrainingSystem",
        "MajorCode",
        "DateOfBirth",
        "Address",
        "Email"
    ];

    private readonly ApplicationDbContext _context;

    public StudentExcelService(ApplicationDbContext context)
    {
        _context = context;
    }

    public byte[] CreateTemplate()
    {
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("Students");
        WriteHeaders(worksheet);
        worksheet.Column(1).Style.NumberFormat.Format = "@";
        worksheet.Column(3).Style.NumberFormat.Format = "0";
        worksheet.Column(6).Style.DateFormat.Format = "yyyy-mm-dd";
        worksheet.SheetView.FreezeRows(1);
        worksheet.Range(1, 1, 1, Headers.Length).SetAutoFilter();
        worksheet.Columns(1, Headers.Length).AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<byte[]> ExportAsync(CancellationToken cancellationToken = default)
    {
        var students = await _context.Students
            .AsNoTracking()
            .OrderBy(student => student.StudentCode)
            .ToListAsync(cancellationToken);

        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add("Students");
        WriteHeaders(worksheet);

        for (var index = 0; index < students.Count; index++)
        {
            var student = students[index];
            var row = index + 2;
            worksheet.Cell(row, 1).Value = student.StudentCode;
            worksheet.Cell(row, 2).Value = student.Name;
            worksheet.Cell(row, 3).Value = student.EnrollmentYear;
            worksheet.Cell(row, 4).Value = student.TrainingSystem;
            worksheet.Cell(row, 5).Value = student.MajorCode;
            worksheet.Cell(row, 6).Value = student.DateOfBirth;
            worksheet.Cell(row, 7).Value = student.Address ?? string.Empty;
            worksheet.Cell(row, 8).Value = student.Email;
        }

        worksheet.Column(1).Style.NumberFormat.Format = "@";
        worksheet.Column(3).Style.NumberFormat.Format = "0";
        worksheet.Column(6).Style.DateFormat.Format = "yyyy-mm-dd";
        worksheet.SheetView.FreezeRows(1);
        worksheet.Range(1, 1, Math.Max(students.Count + 1, 1), Headers.Length).SetAutoFilter();
        worksheet.Columns(1, Headers.Length).AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public async Task<StudentExcelImportPreview> PreviewAsync(
        Stream file,
        StudentExcelImportMode mode,
        CancellationToken cancellationToken = default)
    {
        var rows = ReadRows(file);
        var prepared = await PrepareRowsAsync(rows, mode, cancellationToken);
        return ToPreview(prepared, mode);
    }

    public async Task<StudentExcelImportResult> ImportAsync(
        Stream file,
        StudentExcelImportMode mode,
        CancellationToken cancellationToken = default)
    {
        var rows = ReadRows(file);
        await using var transaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        var prepared = await PrepareRowsAsync(rows, mode, cancellationToken);
        var preview = ToPreview(prepared, mode);
        if (!preview.CanImport)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new StudentExcelImportResult { Preview = preview };
        }

        var studentCodes = prepared
            .Select(row => row.StudentCode)
            .ToArray();
        var existingStudents = await _context.Students
            .Where(student => studentCodes.Contains(student.StudentCode))
            .ToDictionaryAsync(student => student.StudentCode, cancellationToken);

        var addedRows = 0;
        var updatedRows = 0;
        foreach (var row in prepared)
        {
            if (existingStudents.TryGetValue(row.StudentCode, out var student))
            {
                student.Name = row.Name;
                student.EnrollmentYear = row.EnrollmentYear;
                student.TrainingSystem = row.TrainingSystem;
                student.MajorCode = row.MajorCode;
                student.DateOfBirth = row.DateOfBirth;
                student.Address = row.Address;
                student.Email = row.Email;
                updatedRows++;
            }
            else
            {
                _context.Students.Add(new Student
                {
                    StudentCode = row.StudentCode,
                    Name = row.Name,
                    EnrollmentYear = row.EnrollmentYear,
                    TrainingSystem = row.TrainingSystem,
                    MajorCode = row.MajorCode,
                    DateOfBirth = row.DateOfBirth,
                    Address = row.Address,
                    Email = row.Email,
                    UserId = null,
                    IsApproved = true
                });
                addedRows++;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new StudentExcelImportResult
        {
            Applied = true,
            AddedRows = addedRows,
            UpdatedRows = updatedRows,
            Preview = preview
        };
    }

    private async Task<IReadOnlyList<PreparedStudentRow>> PrepareRowsAsync(
        IReadOnlyList<RawStudentRow> rows,
        StudentExcelImportMode mode,
        CancellationToken cancellationToken)
    {
        var codes = rows
            .Select(row => row.StudentCode.Trim())
            .Where(code => code.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var existingCodes = await _context.Students
            .AsNoTracking()
            .Where(student => codes.Contains(student.StudentCode))
            .Select(student => student.StudentCode)
            .ToHashSetAsync(cancellationToken);
        var majorCodes = await _context.Majors
            .AsNoTracking()
            .Select(major => major.MajorCode)
            .ToHashSetAsync(cancellationToken);
        var duplicateCodes = rows
            .Select(row => row.StudentCode.Trim())
            .Where(code => code.Length > 0)
            .GroupBy(code => code, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var preparedRows = new List<PreparedStudentRow>(rows.Count);
        foreach (var row in rows)
        {
            var code = row.StudentCode.Trim();
            var name = row.Name.Trim();
            var trainingSystem = row.TrainingSystem.Trim();
            var majorCode = row.MajorCode.Trim();
            var email = row.Email.Trim();
            var errors = new List<string>();

            if (row.ContainsFormula)
            {
                errors.Add("Không chấp nhận ô chứa công thức Excel.");
            }

            if (code.Length == 0)
            {
                errors.Add("Thiếu mã sinh viên.");
            }
            else if (duplicateCodes.Contains(code))
            {
                errors.Add("Mã sinh viên bị trùng trong file.");
            }

            if (name.Length == 0)
            {
                errors.Add("Thiếu họ và tên.");
            }

            if (!int.TryParse(
                    row.EnrollmentYear,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var enrollmentYear) ||
                enrollmentYear is < 1 or > 9999)
            {
                errors.Add("Năm nhập học phải là số nguyên từ 1 đến 9999.");
            }

            if (trainingSystem is not ("20" or "21"))
            {
                errors.Add("Hệ đào tạo chỉ nhận mã 20 hoặc 21.");
            }

            if (majorCode.Length == 0)
            {
                errors.Add("Thiếu mã ngành học.");
            }
            else if (!majorCodes.Contains(majorCode))
            {
                errors.Add($"Mã ngành '{majorCode}' không tồn tại.");
            }

            if (!TryParseDate(row.DateOfBirth, out var dateOfBirth))
            {
                errors.Add("Ngày sinh phải là ngày Excel hợp lệ hoặc có định dạng yyyy-MM-dd.");
            }

            if (email.Length == 0)
            {
                errors.Add("Thiếu email.");
            }
            else if (!new EmailAddressAttribute().IsValid(email))
            {
                errors.Add("Email không hợp lệ.");
            }

            var exists = code.Length > 0 && existingCodes.Contains(code);
            if (mode == StudentExcelImportMode.Append && exists)
            {
                errors.Add($"Mã sinh viên '{code}' đã tồn tại.");
            }

            preparedRows.Add(new PreparedStudentRow
            {
                RowNumber = row.RowNumber,
                StudentCode = code,
                Name = name,
                EnrollmentYear = enrollmentYear,
                TrainingSystem = trainingSystem,
                MajorCode = majorCode,
                DateOfBirth = dateOfBirth,
                Address = row.Address.Trim(),
                Email = email,
                Exists = exists,
                Errors = errors
            });
        }

        return preparedRows;
    }

    private static StudentExcelImportPreview ToPreview(
        IReadOnlyList<PreparedStudentRow> rows,
        StudentExcelImportMode mode)
    {
        var previewRows = rows.Select(row => new StudentExcelPreviewRow
        {
            RowNumber = row.RowNumber,
            StudentCode = row.StudentCode,
            Name = row.Name,
            EnrollmentYear = row.EnrollmentYear.ToString(CultureInfo.InvariantCulture),
            TrainingSystem = row.TrainingSystem,
            MajorCode = row.MajorCode,
            DateOfBirth = row.DateOfBirth == default
                ? string.Empty
                : row.DateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Address = row.Address,
            Email = row.Email,
            Operation = row.Errors.Count > 0
                ? "Lỗi"
                : row.Exists
                    ? "Cập nhật"
                    : "Thêm mới",
            Errors = row.Errors
        }).ToArray();

        var errorRows = previewRows.Count(row => row.Errors.Count > 0);
        return new StudentExcelImportPreview
        {
            Mode = mode.ToString(),
            TotalRows = previewRows.Length,
            ValidRows = previewRows.Length - errorRows,
            ErrorRows = errorRows,
            Rows = previewRows
        };
    }

    private static List<RawStudentRow> ReadRows(Stream file)
    {
        try
        {
            using var workbook = new XLWorkbook(file);
            var worksheet = workbook.Worksheets.FirstOrDefault(sheet => sheet.Name == "Students")
                ?? throw new InvalidDataException("File Excel phải có sheet tên 'Students'.");
            var usedRange = worksheet.RangeUsed()
                ?? throw new InvalidDataException("Sheet Students không có dữ liệu.");
            var lastColumn = usedRange.RangeAddress.LastAddress.ColumnNumber;
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (var column = 1; column <= lastColumn; column++)
            {
                var header = worksheet.Cell(1, column).GetString().Trim();
                if (header.Length == 0 || !Headers.Contains(header, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Cột {column} không hợp lệ. Hãy dùng đúng các cột trong file mẫu.");
                }

                if (!columns.TryAdd(header, column))
                {
                    throw new InvalidDataException($"Cột '{header}' bị lặp.");
                }
            }

            var missingHeaders = Headers
                .Where(header => !columns.ContainsKey(header))
                .ToArray();
            if (missingHeaders.Length > 0)
            {
                throw new InvalidDataException(
                    $"Thiếu cột bắt buộc: {string.Join(", ", missingHeaders)}.");
            }

            var lastRow = usedRange.RangeAddress.LastAddress.RowNumber;
            var rows = new List<RawStudentRow>();
            for (var rowNumber = 2; rowNumber <= lastRow; rowNumber++)
            {
                if (Enumerable.Range(1, Headers.Length)
                    .All(column => worksheet.Cell(rowNumber, column).IsEmpty()))
                {
                    continue;
                }

                if (rows.Count >= MaximumImportRows)
                {
                    throw new InvalidDataException(
                        $"Mỗi file chỉ được chứa tối đa {MaximumImportRows} dòng dữ liệu.");
                }

                var cells = Headers.ToDictionary(
                    header => header,
                    header => worksheet.Cell(rowNumber, columns[header]),
                    StringComparer.OrdinalIgnoreCase);
                rows.Add(new RawStudentRow
                {
                    RowNumber = rowNumber,
                    StudentCode = ReadCellText(cells["StudentCode"]),
                    Name = ReadCellText(cells["Name"]),
                    EnrollmentYear = ReadCellText(cells["EnrollmentYear"]),
                    TrainingSystem = ReadCellText(cells["TrainingSystem"]),
                    MajorCode = ReadCellText(cells["MajorCode"]),
                    DateOfBirth = ReadCellText(cells["DateOfBirth"]),
                    Address = ReadCellText(cells["Address"]),
                    Email = ReadCellText(cells["Email"]),
                    ContainsFormula = cells.Values.Any(cell => cell.HasFormula)
                });
            }

            if (rows.Count == 0)
            {
                throw new InvalidDataException("File Excel không có dòng dữ liệu để nhập.");
            }

            return rows;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Không thể đọc file Excel. Hãy kiểm tra định dạng .xlsx.", exception);
        }
    }

    private static string ReadCellText(IXLCell cell)
    {
        if (cell.DataType == XLDataType.DateTime)
        {
            return cell.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return cell.GetFormattedString(CultureInfo.InvariantCulture).Trim();
    }

    private static bool TryParseDate(string value, out DateTime date)
    {
        return DateTime.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    private static void WriteHeaders(IXLWorksheet worksheet)
    {
        for (var index = 0; index < Headers.Length; index++)
        {
            worksheet.Cell(1, index + 1).Value = Headers[index];
        }

        var headerRange = worksheet.Range(1, 1, 1, Headers.Length);
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Fill.BackgroundColor = XLColor.LightBlue;
    }

    private sealed class RawStudentRow
    {
        public int RowNumber { get; init; }
        public string StudentCode { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string EnrollmentYear { get; init; } = string.Empty;
        public string TrainingSystem { get; init; } = string.Empty;
        public string MajorCode { get; init; } = string.Empty;
        public string DateOfBirth { get; init; } = string.Empty;
        public string Address { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public bool ContainsFormula { get; init; }
    }

    private sealed class PreparedStudentRow
    {
        public int RowNumber { get; init; }
        public string StudentCode { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int EnrollmentYear { get; init; }
        public string TrainingSystem { get; init; } = string.Empty;
        public string MajorCode { get; init; } = string.Empty;
        public DateTime DateOfBirth { get; init; }
        public string Address { get; init; } = string.Empty;
        public string Email { get; init; } = string.Empty;
        public bool Exists { get; init; }
        public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    }
}
