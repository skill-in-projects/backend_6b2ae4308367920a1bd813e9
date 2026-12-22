using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class StockController : ControllerBase
{
    private readonly string _connectionString;
    private static bool _schemaReady;
    private static readonly SemaphoreSlim SchemaLock = new(1, 1);

    public StockController(IConfiguration configuration)
    {
        _connectionString = configuration["ConnectionStrings:DefaultConnection"] ?? "";
    }

    public record UploadRequest(string? FileName, string? Csv);

    // Every row of the file lands in staging, exactly as it arrived, with its check result.
    [HttpPost("uploads")]
    public async Task<IActionResult> Upload([FromBody] UploadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Csv)) return BadRequest(new { error = "The file is empty." });

        List<StockCsv.StagedRow> rows;
        try
        {
            rows = StockCsv.Check(request.Csv);
        }
        catch (FormatException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        long uploadId;
        await using (var cmd = new NpgsqlCommand("INSERT INTO public.stock_uploads (file_name) VALUES (@file) RETURNING id", conn, tx))
        {
            cmd.Parameters.AddWithValue("file", request.FileName ?? "upload.csv");
            uploadId = (long)(await cmd.ExecuteScalarAsync())!;
        }

        foreach (var row in rows)
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO public.stock_staging (upload_id, line_no, raw_sku, raw_name, raw_price, raw_stock, status, reason)
                VALUES (@upload, @line, @sku, @name, @price, @stock, @status, @reason)", conn, tx);
            cmd.Parameters.AddWithValue("upload", uploadId);
            cmd.Parameters.AddWithValue("line", row.LineNo);
            cmd.Parameters.AddWithValue("sku", row.RawSku);
            cmd.Parameters.AddWithValue("name", row.RawName);
            cmd.Parameters.AddWithValue("price", row.RawPrice);
            cmd.Parameters.AddWithValue("stock", row.RawStock);
            cmd.Parameters.AddWithValue("status", row.IsValid ? "valid" : "invalid");
            cmd.Parameters.AddWithValue("reason", row.Reason);
            await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return Ok(new { uploadId, rowCount = rows.Count, validCount = rows.Count(r => r.IsValid) });
    }

    // The rows of the latest file, with their marks and whether they are already in the catalogue.
    [HttpGet("staging")]
    public async Task<IActionResult> Staging()
    {
        await using var conn = await OpenAsync();

        object? upload = null;
        long uploadId = 0;
        await using (var cmd = new NpgsqlCommand("SELECT id, file_name, uploaded_at FROM public.stock_uploads ORDER BY id DESC LIMIT 1", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                uploadId = reader.GetInt64(0);
                upload = new { id = uploadId, fileName = reader.GetString(1), uploadedAt = reader.GetDateTime(2) };
            }
        }
        if (upload is null) return Ok(new { upload = (object?)null, rows = Array.Empty<object>() });

        var rows = new List<object>();
        await using (var cmd = new NpgsqlCommand(@"
            SELECT line_no, raw_sku, raw_name, raw_price, raw_stock, status, reason, committed_at
            FROM public.stock_staging WHERE upload_id = @upload ORDER BY line_no", conn))
        {
            cmd.Parameters.AddWithValue("upload", uploadId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add(new
                {
                    lineNo = reader.GetInt32(0),
                    sku = reader.GetString(1),
                    name = reader.GetString(2),
                    price = reader.GetString(3),
                    stock = reader.GetString(4),
                    status = reader.GetString(5),
                    reason = reader.GetString(6),
                    committed = !reader.IsDBNull(7),
                });
            }
        }

        return Ok(new { upload, rows });
    }

    // Moves the green rows of the latest file into the catalogue. Red rows stay in staging.
    [HttpPost("commit")]
    public async Task<IActionResult> Commit()
    {
        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var committed = new List<object>();
        await using (var cmd = new NpgsqlCommand(@"
            WITH latest AS (SELECT MAX(id) AS id FROM public.stock_uploads),
            picked AS (
                SELECT s.id, s.line_no, s.raw_sku, s.raw_name, s.raw_price, s.raw_stock
                FROM public.stock_staging s JOIN latest ON s.upload_id = latest.id
                WHERE s.status = 'valid' AND s.committed_at IS NULL
            ),
            upserted AS (
                INSERT INTO public.catalogue_products (sku, name, price, stock, updated_at)
                SELECT trim(raw_sku), trim(raw_name), trim(raw_price)::numeric, trim(raw_stock)::int, now() FROM picked
                ON CONFLICT (sku) DO UPDATE SET name = EXCLUDED.name, price = EXCLUDED.price,
                    stock = EXCLUDED.stock, updated_at = now()
                RETURNING sku
            ),
            marked AS (
                UPDATE public.stock_staging s SET committed_at = now()
                FROM picked WHERE s.id = picked.id
                RETURNING s.line_no, s.raw_sku
            )
            SELECT line_no, raw_sku FROM marked ORDER BY line_no", conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                committed.Add(new { lineNo = reader.GetInt32(0), sku = reader.GetString(1) });
        }

        await tx.CommitAsync();
        return Ok(new { committed, count = committed.Count });
    }

    [HttpGet("catalogue")]
    public async Task<IActionResult> Catalogue()
    {
        await using var conn = await OpenAsync();
        var products = new List<object>();
        await using var cmd = new NpgsqlCommand(
            "SELECT sku, name, price, stock, updated_at FROM public.catalogue_products ORDER BY sku", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            products.Add(new
            {
                sku = reader.GetString(0),
                name = reader.GetString(1),
                price = reader.GetDecimal(2),
                stock = reader.GetInt32(3),
                updatedAt = reader.GetDateTime(4),
            });
        }
        return Ok(products);
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        if (!_schemaReady)
        {
            await SchemaLock.WaitAsync();
            try
            {
                if (!_schemaReady)
                {
                    await CreateSchemaAsync(conn);
                    _schemaReady = true;
                }
            }
            finally
            {
                SchemaLock.Release();
            }
        }
        return conn;
    }

    private static async Task CreateSchemaAsync(NpgsqlConnection conn)
    {
        const string sql = @"
            CREATE TABLE IF NOT EXISTS public.stock_uploads (
                id bigserial PRIMARY KEY,
                file_name text NOT NULL,
                uploaded_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS public.stock_staging (
                id bigserial PRIMARY KEY,
                upload_id bigint NOT NULL REFERENCES public.stock_uploads(id),
                line_no int NOT NULL,
                raw_sku text NOT NULL,
                raw_name text NOT NULL,
                raw_price text NOT NULL,
                raw_stock text NOT NULL,
                status text NOT NULL,
                reason text NOT NULL,
                committed_at timestamptz
            );
            CREATE TABLE IF NOT EXISTS public.catalogue_products (
                sku text PRIMARY KEY,
                name text NOT NULL,
                price numeric NOT NULL,
                stock int NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );";
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
