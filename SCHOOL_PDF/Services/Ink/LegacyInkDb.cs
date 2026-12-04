using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.Sqlite;

namespace SchoolPdf.Services.Ink;

/// <summary>旧版侧车（SQLite：Ink\{名称}.{哈希}.db）的只读读取器，只服务一次性迁移。
/// 新版本不再创建 .db，全部数据落到 .uink 侧车。</summary>
internal static class LegacyInkDb
{
    internal sealed class Snapshot
    {
        public readonly Dictionary<int, byte[]> Pages = new();
        public readonly Dictionary<int, byte[]> Slots = new();
        public readonly Dictionary<string, string> View = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>读一份旧 .db；打不开或表缺失返回 null（按"没有可迁移数据"处理）。</summary>
    internal static Snapshot? TryRead(string dbPath)
    {
        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
            };
            var snapshot = new Snapshot();
            using (var conn = new SqliteConnection(csb.ToString()))
            {
                conn.Open();
                ReadBlobs(conn, "pdf_strokes", "page", snapshot.Pages);
                ReadBlobs(conn, "board_strokes", "slot", snapshot.Slots);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT k, v FROM view_state";
                try
                {
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                        snapshot.View[reader.GetString(0)] = reader.GetString(1);
                }
                catch (SqliteException)
                {
                    // 老得不能再老的库可能没有 view_state 表：视图状态丢了不影响墨迹
                }
            }

            // 连接池默认会把句柄留在进程里，迁移后要改名 .migrated 必须先放开
            SqliteConnection.ClearAllPools();
            return snapshot;
        }
        catch (Exception ex)
        {
            App.Log("LegacyInkDb.TryRead", ex);
            return null;
        }
    }

    private static void ReadBlobs(SqliteConnection conn, string table, string keyColumn, Dictionary<int, byte[]> target)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {keyColumn}, data FROM {table}";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1))
                    continue;
                target[reader.GetInt32(0)] = (byte[])reader[1];
            }
        }
        catch (SqliteException)
        {
            // 缺表：这类数据就是没有
        }
    }
}