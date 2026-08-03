using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using RTSP.Domain.Entities;
using RTSP.Domain.Interfaces;

namespace RTSP.Infrastructure.Services;

public class CameraRepository : ICameraRepository
{
    private readonly string _connectionString;

    public CameraRepository(string dbPath)
    {
        _connectionString = $"Data Source={dbPath}";
        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Cameras (
                Id       INTEGER PRIMARY KEY AUTOINCREMENT,
                Name     TEXT    NOT NULL,
                Url      TEXT    NOT NULL,
                Type     INTEGER NOT NULL DEFAULT 0,
                MaskFile TEXT
            )
            """;
        cmd.ExecuteNonQuery();

        // Migration: add MaskFile to existing databases that don't have it yet
        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Cameras ADD COLUMN MaskFile TEXT";
            alter.ExecuteNonQuery();
        }
        catch (SqliteException) { /* column already exists */ }
    }

    public async Task<IEnumerable<Camera>> GetAllAsync()
    {
        var cameras = new List<Camera>();
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, Url, Type, MaskFile FROM Cameras ORDER BY Name";
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            cameras.Add(new Camera
            {
                Id       = reader.GetInt32(0),
                Name     = reader.GetString(1),
                Url      = reader.GetString(2),
                Type     = (StreamType)reader.GetInt32(3),
                MaskFile = reader.IsDBNull(4) ? null : reader.GetString(4)
            });
        }
        return cameras;
    }

    public async Task<Camera> AddAsync(Camera camera)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Cameras (Name, Url, Type)
            VALUES ($name, $url, $type);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$name", camera.Name);
        cmd.Parameters.AddWithValue("$url",  camera.Url);
        cmd.Parameters.AddWithValue("$type", (int)camera.Type);
        camera.Id = (int)(long)(await cmd.ExecuteScalarAsync())!;
        return camera;
    }

    public async Task UpdateAsync(Camera camera)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Cameras SET Name=$name, Url=$url, Type=$type, MaskFile=$maskFile WHERE Id=$id";
        cmd.Parameters.AddWithValue("$name",     camera.Name);
        cmd.Parameters.AddWithValue("$url",      camera.Url);
        cmd.Parameters.AddWithValue("$type",     (int)camera.Type);
        cmd.Parameters.AddWithValue("$maskFile", (object?)camera.MaskFile ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id",       camera.Id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteAsync(int id)
    {
        using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Cameras WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }
}
