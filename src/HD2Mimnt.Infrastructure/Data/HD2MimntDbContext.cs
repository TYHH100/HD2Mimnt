using HD2Mimnt.Core.Interfaces;
using HD2Mimnt.Infrastructure.Repositories;
using Microsoft.Data.Sqlite;

namespace HD2Mimnt.Infrastructure.Data;

/// <summary>
/// SQLite 数据库上下文
/// 使用 WAL 模式以提高并发性能
/// </summary>
public class HD2MimntDbContext : IDisposable, IAppDatabase
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private int _disposed;

    public string DatabasePath { get; }

    public HD2MimntDbContext(string databasePath)
    {
        DatabasePath = databasePath;
        // DefaultTimeout 是 Microsoft.Data.Sqlite 自己实现的 BUSY 重试上限：数据盘被外部写入占满时
        // 提交可能排队数秒，5 秒会把瞬时抖动直接抛成 SQLITE_BUSY，故放宽到 15 秒。
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true, DefaultTimeout = 15
        }.ToString();
    }

    /// <summary>调用方独占连接并负责释放；连接不跨 Repository 操作共享。</summary>
    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            using var timeout = connection.CreateCommand();
            // 一次往返设置全部连接级 PRAGMA：
            // - busy_timeout 与 DefaultTimeout 一致，双保险处理写锁竞争（含外部进程占用）；
            // - foreign_keys 必须显式开启，不依赖 SQLite 构建时的默认值；
            // - temp_store/cache_size/mmap_size 让排序与常用页留在内存，数据盘繁忙时读操作不再排队。
            //   库通常只有数 MB，16MB 页缓存 + 64MB 映射足够整库常驻。
            timeout.CommandText =
                "PRAGMA busy_timeout=15000; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY; " +
                "PRAGMA cache_size=-16000; PRAGMA mmap_size=67108864;";
            await timeout.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public async Task InitializeDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await _initializationGate.WaitAsync(cancellationToken);
        try
        {
            // 跨进程文件锁串行化结构迁移：UI、任务/预览 Worker、Agent、CLI 可能同时启动，
            // 首次升级时并发执行补列/索引/触发器重建会相互冲突或把瞬时 schema 变化暴露给另一方。
            using var initLock = await AcquireInitializationLockAsync(cancellationToken);
            await InitializeSchemaAsync(cancellationToken);
        }
        finally { _initializationGate.Release(); }
    }

    private async Task<InitializationLock> AcquireInitializationLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = Path.GetFullPath(DatabasePath) + ".init.lock";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1, FileOptions.None);
                return new InitializationLock(stream, lockPath);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (IOException ex)
            {
                throw new TimeoutException($"等待数据库初始化锁超时：{lockPath}", ex);
            }
        }
    }

    private sealed class InitializationLock(FileStream stream, string path) : IDisposable
    {
        public void Dispose()
        {
            stream.Dispose();
            // 释放后尝试删除锁文件；若另一进程已打开它则删除会失败，保留该文件不影响后续加锁。
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>VACUUM INTO 生成一致快照；备份包内只需要这一份自洽的数据库文件。</summary>
    public async Task CreateSnapshotAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "VACUUM INTO @destination";
        command.Parameters.AddWithValue("@destination", destinationPath);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>端口实现：校验任意数据库文件的完整性。</summary>
    public Task<bool> IsHealthyAsync(string databasePath, CancellationToken cancellationToken = default)
        => DatabaseIntegrityGuard.IsHealthyAsync(databasePath, cancellationToken);

    /// <summary>端口实现：建表补齐结构。</summary>
    Task IAppDatabase.InitializeAsync(CancellationToken cancellationToken)
        => InitializeDatabaseAsync(cancellationToken);

    /// <summary>端口实现：打开指定文件上的设置仓储。</summary>
    public ISettingsRepository OpenSettingsRepository(string databasePath) => new SettingsRepository(databasePath);

    /// <summary>
    /// 以在线备份方式把外部数据库文件的内容替换导入当前库（事务替换，不关闭其它操作的连接）。
    /// </summary>
    public async Task ImportFromAsync(string sourceDatabasePath, CancellationToken cancellationToken = default)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourceDatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        await source.OpenAsync(cancellationToken);
        using var target = await OpenConnectionAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        source.BackupDatabase(target);
    }

    /// <summary>
    /// 新库升级增强：FTS 一次性 rebuild（SettingsMigrations 标记）、部署 NOCASE 索引换名重建、
    /// 清单 GUID 表达式索引。全部带表/列存在性防护，老库缺列缺表时跳过而不是阻断初始化。
    /// </summary>
    private static async Task EnsureUpgradeEnhancementsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // 旧版本使用过的 DeploymentTransactions 仍带指向 Mods/Profiles/LogicalMods 的无级联外键，
        // 当前版本已不再读写；清空遗留行，避免删除模组或配置时因外键约束失败。空表只读检查，不产生写入。
        using (var legacyTableCheck = connection.CreateCommand())
        {
            legacyTableCheck.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'DeploymentTransactions'";
            if (Convert.ToInt64(await legacyTableCheck.ExecuteScalarAsync(cancellationToken)) > 0)
            {
                using var legacyRowsCheck = connection.CreateCommand();
                legacyRowsCheck.CommandText = "SELECT EXISTS(SELECT 1 FROM DeploymentTransactions LIMIT 1)";
                if (Convert.ToInt64(await legacyRowsCheck.ExecuteScalarAsync(cancellationToken)) > 0)
                {
                    using var clearLegacy = connection.CreateCommand();
                    clearLegacy.CommandText = "DELETE FROM DeploymentTransactions";
                    await clearLegacy.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        // FTS 一次性修复：旧触发器可能已写出不一致词条，rebuild 是全量重扫——
        // 只在首次升级执行一次并落标记，不再每次启动都扫。
        using (var settingsMigrationsCheck = connection.CreateCommand())
        {
            settingsMigrationsCheck.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SettingsMigrations'";
            if (Convert.ToInt64(await settingsMigrationsCheck.ExecuteScalarAsync(cancellationToken)) > 0)
            {
                using var ftsMarkerCheck = connection.CreateCommand();
                ftsMarkerCheck.CommandText = "SELECT COUNT(*) FROM SettingsMigrations WHERE Id = 'ModsFts.RebuildDone'";
                if (Convert.ToInt64(await ftsMarkerCheck.ExecuteScalarAsync(cancellationToken)) == 0)
                {
                    using var ftsRebuild = connection.CreateCommand();
                    ftsRebuild.CommandText = @"
                        INSERT INTO ModsFTS(ModsFTS) VALUES('rebuild');
                        INSERT OR REPLACE INTO SettingsMigrations(Id) VALUES('ModsFts.RebuildDone')";
                    await ftsRebuild.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        // 部署查询用 GamePath COLLATE NOCASE 匹配，BINARY 索引无法 seek：换名重建为 NOCASE 索引
        // （旧索引存在才删除、新索引缺失才创建；两者都已就绪时保持零 DDL，避免每次子进程启动
        // 都改动 schema，与主进程的删除/写入并发冲突）。
        // 极老库可能缺部署表：缺表时跳过，schema 脚本建表后下次启动再建索引。
        using (var deploymentTablesCheck = connection.CreateCommand())
        {
            deploymentTablesCheck.CommandText = @"
                SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'
                    AND name IN ('DeploymentRecords', 'DeploymentFiles')";
            if (Convert.ToInt64(await deploymentTablesCheck.ExecuteScalarAsync(cancellationToken)) == 2)
            {
                foreach (var (oldIndex, newIndex, newIndexSql) in new[]
                         {
                             ("idx_deployment_gamepath_mod", "idx_deployment_gamepath_mod_nocase",
                                 "CREATE INDEX IF NOT EXISTS idx_deployment_gamepath_mod_nocase ON DeploymentRecords(GamePath COLLATE NOCASE, ModId)"),
                             ("idx_deploymentfiles_gamepath_target", "idx_deploymentfiles_gamepath_target_nocase",
                                 "CREATE INDEX IF NOT EXISTS idx_deploymentfiles_gamepath_target_nocase ON DeploymentFiles(GamePath COLLATE NOCASE, TargetPath COLLATE NOCASE)")
                         })
                {
                    var hasOldIndex = await IndexExistsAsync(connection, oldIndex, cancellationToken);
                    var hasNewIndex = await IndexExistsAsync(connection, newIndex, cancellationToken);
                    if (!hasOldIndex && hasNewIndex) continue;
                    using var indexCommand = connection.CreateCommand();
                    indexCommand.CommandText = (hasOldIndex ? $"DROP INDEX IF EXISTS {oldIndex};\n" : string.Empty) +
                        (hasNewIndex ? string.Empty : newIndexSql);
                    await indexCommand.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        // 清单 GUID 判重查询逐行 json_extract 全表扫：表达式索引（COLLATE 与查询左侧一致）。
        // 老库 Mods 可能还没有 ManifestJson 列（升级补列在别处），缺列时跳过，下次启动再建。
        using (var manifestColumnCheck = connection.CreateCommand())
        {
            manifestColumnCheck.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = 'ManifestJson'";
            if (Convert.ToInt64(await manifestColumnCheck.ExecuteScalarAsync(cancellationToken)) > 0)
            {
                using var manifestGuidIndexCommand = connection.CreateCommand();
                manifestGuidIndexCommand.CommandText =
                    "CREATE INDEX IF NOT EXISTS idx_mods_manifest_guid ON Mods(json_extract(ManifestJson, '$.Guid') COLLATE NOCASE)";
                await manifestGuidIndexCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    // 老库的 Mods 可能缺少 FTS 内容列，rebuild 会直接读这两列并报 no such column。
    private static async Task EnsureLegacyModsColumnsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Mods'";
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken)) == 0) return;
        foreach (var column in new[] { "Author", "Description" })
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = @Column";
            check.Parameters.AddWithValue("@Column", column);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) != 0) continue;
            using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE Mods ADD COLUMN {column} TEXT";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private const string ModsFtsInsertTriggerSql = """
        CREATE TRIGGER mods_fts_insert AFTER INSERT ON Mods BEGIN
            INSERT INTO ModsFTS(rowid, Id, Name, Description, Author)
            VALUES (new.rowid, new.Id, new.Name, new.Description, new.Author);
        END
        """;

    private const string ModsFtsUpdateTriggerSql = """
        CREATE TRIGGER mods_fts_update AFTER UPDATE ON Mods BEGIN
            INSERT INTO ModsFTS(ModsFTS, rowid, Id, Name, Description, Author)
            VALUES ('delete', old.rowid, old.Id, old.Name, old.Description, old.Author);
            INSERT INTO ModsFTS(rowid, Id, Name, Description, Author)
            VALUES (new.rowid, new.Id, new.Name, new.Description, new.Author);
        END
        """;

    private const string ModsFtsDeleteTriggerSql = """
        CREATE TRIGGER mods_fts_delete AFTER DELETE ON Mods BEGIN
            INSERT INTO ModsFTS(ModsFTS, rowid, Id, Name, Description, Author)
            VALUES ('delete', old.rowid, old.Id, old.Name, old.Description, old.Author);
        END
        """;

    /// <summary>
    /// FTS5 同步触发器按需创建：定义已匹配时零 DDL，只有缺失或旧定义才在事务内重建。
    /// 每次初始化都 DROP/CREATE 触发器会让每个子进程（任务/预览 Worker）启动时都改变 schema，
    /// 与主进程删除模组（依赖删除触发器）并发时 FTS5 内部准备会失败并报 no such table: Mods。
    /// </summary>
    private static async Task EnsureModsFtsTriggersAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var expected = new (string Name, string Sql)[]
        {
            ("mods_fts_insert", ModsFtsInsertTriggerSql),
            ("mods_fts_update", ModsFtsUpdateTriggerSql),
            ("mods_fts_delete", ModsFtsDeleteTriggerSql)
        };
        var existing = await ReadModsFtsTriggersAsync(connection, null, cancellationToken);
        if (TriggersMatch(existing, expected)) return;

        // BEGIN IMMEDIATE 先取得写锁，事务内复查避免重复重建；与初始化文件锁共同覆盖多进程启动。
        using var transaction = connection.BeginTransaction(deferred: false);
        existing = await ReadModsFtsTriggersAsync(connection, transaction, cancellationToken);
        if (TriggersMatch(existing, expected))
        {
            transaction.Commit();
            return;
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                DROP TRIGGER IF EXISTS mods_fts_insert;
                {ModsFtsInsertTriggerSql};
                DROP TRIGGER IF EXISTS mods_fts_update;
                {ModsFtsUpdateTriggerSql};
                DROP TRIGGER IF EXISTS mods_fts_delete;
                {ModsFtsDeleteTriggerSql};
                INSERT INTO ModsFTS(ModsFTS) VALUES('rebuild');
                INSERT OR REPLACE INTO SettingsMigrations(Id) VALUES('ModsFts.RebuildDone');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        transaction.Commit();
    }

    private static async Task<Dictionary<string, string>> ReadModsFtsTriggersAsync(
        SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var read = connection.CreateCommand();
        if (transaction != null) read.Transaction = transaction;
        read.CommandText = """
            SELECT name, sql FROM sqlite_master
            WHERE type = 'trigger' AND name IN ('mods_fts_insert', 'mods_fts_update', 'mods_fts_delete')
            """;
        using var reader = await read.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (!reader.IsDBNull(1)) existing[reader.GetString(0)] = reader.GetString(1);
        return existing;
    }

    private static bool TriggersMatch(Dictionary<string, string> existing,
        (string Name, string Sql)[] expected)
        => expected.All(trigger => existing.TryGetValue(trigger.Name, out var sql)
            && TriggerSqlMatches(sql, trigger.Sql));

    private static bool TriggerSqlMatches(string existing, string expected)
        => string.Equals(NormalizeTriggerSql(existing), NormalizeTriggerSql(expected), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTriggerSql(string sql)
    {
        var collapsed = System.Text.RegularExpressions.Regex.Replace(sql.Trim(), @"\s+", " ");
        return collapsed.TrimEnd().TrimEnd(';').TrimEnd();
    }

    private static async Task<bool> IndexExistsAsync(SqliteConnection connection, string name, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = @Name";
        command.Parameters.AddWithValue("@Name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    private async Task InitializeSchemaAsync(CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken);
        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            await journal.ExecuteNonQueryAsync(cancellationToken);
        }
        await EnsureLegacyModsColumnsAsync(connection, cancellationToken);

        var sql = @"
            CREATE TABLE IF NOT EXISTS Mods (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Version TEXT NOT NULL,
                Author TEXT,
                Description TEXT,
                Path TEXT NOT NULL,
                Category INTEGER NOT NULL DEFAULT 0,
                Tags TEXT,
                UserTags TEXT,
                ResourceTypeIds TEXT,
                BslRole INTEGER,
                BslDetectionVersion INTEGER NOT NULL DEFAULT 0,
                WorkflowType TEXT,
                ImportedAt TEXT NOT NULL,
                ModifiedAt TEXT NOT NULL,
                Size INTEGER,
                Hash TEXT,
                ContentFingerprint TEXT,
                ThumbnailPath TEXT,
                Source INTEGER NOT NULL DEFAULT 0,
                Status INTEGER NOT NULL DEFAULT 0,
                Notice INTEGER NOT NULL DEFAULT 0,
                ManifestJson TEXT,
                ContainsScripts INTEGER NOT NULL DEFAULT 0,
                NexusModId INTEGER
            );

            CREATE INDEX IF NOT EXISTS idx_mods_name ON Mods(Name);
            CREATE INDEX IF NOT EXISTS idx_mods_category ON Mods(Category);

            CREATE TABLE IF NOT EXISTS Profiles (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE,
                Description TEXT,
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT NOT NULL,
                IsActive INTEGER NOT NULL,
                IsDefault INTEGER NOT NULL DEFAULT 0,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                IsLuaGroupCollapsed INTEGER NOT NULL DEFAULT 0,
                LuaSeparatorColor TEXT NOT NULL DEFAULT '',
                IsLibraryLayout INTEGER NOT NULL DEFAULT 0,
                DefaultMigrationStateJson TEXT NOT NULL DEFAULT '{}'
            );

            CREATE TABLE IF NOT EXISTS ProfileMods (
                ProfileId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                Enabled INTEGER NOT NULL,
                [Order] INTEGER NOT NULL,
                OptionsJson TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (ProfileId, ModId),
                FOREIGN KEY (ProfileId) REFERENCES Profiles(Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_profilemods_order ON ProfileMods([Order]);

            CREATE TABLE IF NOT EXISTS ProfileSeparators (
                Id TEXT PRIMARY KEY,
                ProfileId TEXT NOT NULL,
                Name TEXT NOT NULL,
                [Order] INTEGER NOT NULL,
                IsCollapsed INTEGER NOT NULL DEFAULT 0,
                MemberCount INTEGER,
                Color TEXT NOT NULL DEFAULT '',
                FOREIGN KEY (ProfileId) REFERENCES Profiles(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_profile_separators_profile_order ON ProfileSeparators(ProfileId, [Order]);

            CREATE TABLE IF NOT EXISTS ProfileLogicalMods (
                ProfileId TEXT NOT NULL,
                LogicalModId TEXT NOT NULL,
                Enabled INTEGER NOT NULL,
                [Order] INTEGER NOT NULL,
                EnabledComponentIds TEXT NOT NULL DEFAULT '[]',
                ComponentConfigurations TEXT NOT NULL DEFAULT '{}',
                PRIMARY KEY (ProfileId, LogicalModId),
                FOREIGN KEY (ProfileId) REFERENCES Profiles(Id) ON DELETE CASCADE,
                FOREIGN KEY (LogicalModId) REFERENCES LogicalMods(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_profilelogicalmods_order ON ProfileLogicalMods([Order]);
            CREATE INDEX IF NOT EXISTS idx_profilelogicalmods_enabled ON ProfileLogicalMods(Enabled);

            CREATE TABLE IF NOT EXISTS Tasks (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Type TEXT NOT NULL,
                Status INTEGER NOT NULL,
                Progress REAL,
                Stage TEXT,
                CurrentItem TEXT,
                Message TEXT,
                StartTime TEXT NOT NULL,
                EndTime TEXT,
                Errors TEXT,
                Result TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_tasks_status ON Tasks(Status);
            CREATE INDEX IF NOT EXISTS idx_tasks_starttime ON Tasks(StartTime DESC);

            CREATE TABLE IF NOT EXISTS DeploymentRecords (
                Id TEXT PRIMARY KEY,
                SessionId TEXT NOT NULL,
                ProfileId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                Workflow TEXT,
                DeploymentMethod TEXT,
                StartTime TEXT NOT NULL,
                EndTime TEXT,
                Status TEXT,
                OptionsSnapshotJson TEXT,
                DeploymentOrderIndex INTEGER,
                ModVersion TEXT,
                GamePath TEXT,
                DeploymentOrder TEXT,
                AppliedAt TEXT,
                FOREIGN KEY (ProfileId) REFERENCES Profiles(Id),
                FOREIGN KEY (ModId) REFERENCES Mods(Id)
            );

            CREATE INDEX IF NOT EXISTS idx_deployment_session ON DeploymentRecords(SessionId);
            CREATE INDEX IF NOT EXISTS idx_deployment_mod ON DeploymentRecords(ModId);

            CREATE TABLE IF NOT EXISTS DeploymentFiles (
                Id TEXT PRIMARY KEY,
                DeploymentId TEXT NOT NULL,
                ModId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                TargetPath TEXT NOT NULL,
                Method TEXT,
                GamePath TEXT,
                SourceKey TEXT,
                SourceRelativePath TEXT,
                FOREIGN KEY (DeploymentId) REFERENCES DeploymentRecords(Id) ON DELETE CASCADE,
                FOREIGN KEY (ModId) REFERENCES Mods(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_deploymentfiles_deployment ON DeploymentFiles(DeploymentId);
            CREATE INDEX IF NOT EXISTS idx_deploymentfiles_mod ON DeploymentFiles(ModId);
            CREATE INDEX IF NOT EXISTS idx_deploymentfiles_target ON DeploymentFiles(TargetPath);

            CREATE TABLE IF NOT EXISTS PlatformCredentials (
                PlatformId TEXT PRIMARY KEY,
                ProtectedApiKey BLOB NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Settings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS SettingsMigrations (
                Id TEXT PRIMARY KEY
            );

            CREATE TABLE IF NOT EXISTS PlatformCaches (
                Id TEXT PRIMARY KEY,
                PlatformId TEXT NOT NULL,
                PlatformModId TEXT NOT NULL,
                CachedData TEXT NOT NULL,
                CachedAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                Etag TEXT NOT NULL DEFAULT ''
            );

            CREATE INDEX IF NOT EXISTS idx_platformcaches_platform ON PlatformCaches(PlatformId, PlatformModId);
            CREATE INDEX IF NOT EXISTS idx_platformcaches_expiresat ON PlatformCaches(ExpiresAt);

            CREATE TABLE IF NOT EXISTS Plugins (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Version TEXT NOT NULL,
                Author TEXT,
                Description TEXT,
                ManifestPath TEXT NOT NULL,
                AssemblyPath TEXT NOT NULL,
                AssemblySha256 TEXT,
                InstalledAt TEXT NOT NULL,
                Enabled INTEGER NOT NULL DEFAULT 1,
                PermissionMode TEXT NOT NULL DEFAULT 'Sandbox',
                MaxChildProcesses INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_plugins_name ON Plugins(Name);
            CREATE INDEX IF NOT EXISTS idx_plugins_enabled ON Plugins(Enabled);

            CREATE TABLE IF NOT EXISTS PluginPermissions (
                Id TEXT PRIMARY KEY,
                PluginId TEXT NOT NULL,
                Permission TEXT NOT NULL,
                Granted INTEGER NOT NULL DEFAULT 0,
                GrantedAt TEXT,
                FOREIGN KEY (PluginId) REFERENCES Plugins(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_pluginpermissions_pluginid ON PluginPermissions(PluginId);

            -- 用户在权限页手动追加的只读位置（文件/目录白名单）
            CREATE TABLE IF NOT EXISTS PluginReadPaths (
                Id TEXT PRIMARY KEY,
                PluginId TEXT NOT NULL,
                Path TEXT NOT NULL,
                IsDirectory INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (PluginId) REFERENCES Plugins(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_pluginreadpaths_pluginid ON PluginReadPaths(PluginId);

            CREATE TABLE IF NOT EXISTS PluginExecutionHistory (
                Id TEXT PRIMARY KEY,
                PluginId TEXT NOT NULL,
                Command TEXT NOT NULL,
                StartTime TEXT NOT NULL,
                EndTime TEXT,
                Status TEXT NOT NULL,
                Result TEXT,
                Error TEXT,
                FOREIGN KEY (PluginId) REFERENCES Plugins(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_pluginexecution_pluginid ON PluginExecutionHistory(PluginId);
            CREATE INDEX IF NOT EXISTS idx_pluginexecution_starttime ON PluginExecutionHistory(StartTime DESC);

            -- 插件审计日志：仅由主程序追加写入，不设外键（卸载插件也不级联删除审计记录）。
            CREATE TABLE IF NOT EXISTS PluginAuditLog (
                Id TEXT PRIMARY KEY,
                PluginId TEXT NOT NULL,
                TraceId TEXT NOT NULL,
                ParentId TEXT,
                Kind TEXT NOT NULL,
                Action TEXT NOT NULL,
                Summary TEXT NOT NULL,
                DetailJson TEXT,
                Status TEXT NOT NULL,
                IsSensitive INTEGER NOT NULL DEFAULT 0,
                IsRedacted INTEGER NOT NULL DEFAULT 0,
                StartedAt TEXT NOT NULL,
                DurationMs INTEGER NOT NULL DEFAULT 0,
                PrevHash TEXT NOT NULL,
                Hash TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_pluginaudit_pluginid ON PluginAuditLog(PluginId);
            CREATE INDEX IF NOT EXISTS idx_pluginaudit_traceid ON PluginAuditLog(TraceId);
            CREATE INDEX IF NOT EXISTS idx_pluginaudit_startedat ON PluginAuditLog(StartedAt DESC);

            -- 每个插件的审计链头（记录数、最新哈希与裁剪后的链起点），用于发现尾部记录被删除或截断。
            CREATE TABLE IF NOT EXISTS PluginAuditChainHeads (
                PluginId TEXT PRIMARY KEY,
                EntryCount INTEGER NOT NULL,
                HeadHash TEXT NOT NULL,
                BaseHash TEXT NOT NULL DEFAULT 'GENESIS'
            );

            CREATE TABLE IF NOT EXISTS ExternalTools (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Description TEXT,
                ExecutablePath TEXT NOT NULL,
                Arguments TEXT,
                WorkingDirectory TEXT,
                Icon TEXT,
                SupportedExtensions TEXT,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                DisplayOrder INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_externaltools_enabled ON ExternalTools(IsEnabled);
            CREATE INDEX IF NOT EXISTS idx_externaltools_displayorder ON ExternalTools(DisplayOrder);

            -- AI Provider Configs table
            CREATE TABLE IF NOT EXISTS AIProviderConfigs (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Type INTEGER NOT NULL,
                ApiEndpoint TEXT NOT NULL,
                ApiKey TEXT,
                Model TEXT,
                IsEnabled INTEGER NOT NULL DEFAULT 0,
                MaxTokens INTEGER NOT NULL DEFAULT 4000,
                Temperature REAL NOT NULL DEFAULT 0.7,
                EnableThinking INTEGER NOT NULL DEFAULT 0,
                ThinkingEffort TEXT NOT NULL DEFAULT 'medium',
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_aiproviderconfigs_enabled ON AIProviderConfigs(IsEnabled);

            -- FTS5 全文搜索索引（优化 SearchByName 性能）
            CREATE VIRTUAL TABLE IF NOT EXISTS ModsFTS USING fts5(
                Id UNINDEXED,
                Name,
                Description,
                Author,
                content='Mods',
                content_rowid='rowid'
            );

            -- FTS5 触发器：插入时同步
            -- ModsFTS 是 external content 表，更新/删除必须用 'delete' 特殊命令传入旧值；
            -- 直接 UPDATE/DELETE 会按内容表新值反查旧词条，名称含数字/符号时抛 SQLITE_CORRUPT。
            -- 触发器由 EnsureModsFtsTriggersAsync 按需创建：定义已匹配时不重建，避免每次子进程
            -- 启动都 DROP/CREATE 触发器改变 schema，与主进程的模组删除并发时导致 FTS 内部报
            -- no such table: Mods / vtable constructor failed。

            -- 旧触发器可能已写出不一致的词条：由 InitializeSchemaAsync 的一次性 rebuild
            -- （SettingsMigrations 标记）修复，不在每次启动做全量重扫。

            -- Logical Mods table (HD2IAS nested archive support)
            CREATE TABLE IF NOT EXISTS LogicalMods (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Version TEXT NOT NULL DEFAULT '',
                Author TEXT NOT NULL DEFAULT '',
                Description TEXT NOT NULL DEFAULT '',
                ManifestVersion INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT NOT NULL,
                TotalSize INTEGER NOT NULL DEFAULT 0,
                ThumbnailPath TEXT,
                Tags TEXT NOT NULL DEFAULT '[]',
                Metadata TEXT NOT NULL DEFAULT '{}'
            );

            CREATE INDEX IF NOT EXISTS idx_logicalmods_name ON LogicalMods(Name);
            CREATE INDEX IF NOT EXISTS idx_logicalmods_createdat ON LogicalMods(CreatedAt DESC);

            -- Logical Mod Components table
            CREATE TABLE IF NOT EXISTS LogicalModComponents (
                Id TEXT PRIMARY KEY,
                LogicalModId TEXT NOT NULL,
                ComponentId TEXT NOT NULL,
                Type INTEGER NOT NULL,
                Name TEXT NOT NULL,
                SourcePackageId TEXT NOT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                Enabled INTEGER NOT NULL DEFAULT 1,
                Dependencies TEXT NOT NULL DEFAULT '[]',
                Metadata TEXT NOT NULL DEFAULT '{}',
                FOREIGN KEY (LogicalModId) REFERENCES LogicalMods(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_components_logicalmodid ON LogicalModComponents(LogicalModId);
            CREATE INDEX IF NOT EXISTS idx_components_type ON LogicalModComponents(Type);

            -- Package Sources table
            CREATE TABLE IF NOT EXISTS PackageSources (
                Id TEXT PRIMARY KEY,
                LogicalModId TEXT NOT NULL,
                Name TEXT NOT NULL,
                PhysicalPath TEXT NOT NULL,
                ArchiveType INTEGER NOT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                Hash TEXT NOT NULL DEFAULT '',
                LastModified TEXT NOT NULL,
                ParentPackageId TEXT,
                Depth INTEGER NOT NULL DEFAULT 0,
                PathInParent TEXT,
                FOREIGN KEY (LogicalModId) REFERENCES LogicalMods(Id) ON DELETE CASCADE,
                FOREIGN KEY (ParentPackageId) REFERENCES PackageSources(Id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_packages_logicalmodid ON PackageSources(LogicalModId);
            CREATE INDEX IF NOT EXISTS idx_packages_hash ON PackageSources(Hash);

            -- Deployable Files table
            CREATE TABLE IF NOT EXISTS DeployableFiles (
                Id TEXT PRIMARY KEY,
                ComponentId TEXT NOT NULL,
                SourcePath TEXT NOT NULL,
                TargetPath TEXT NOT NULL,
                Size INTEGER NOT NULL DEFAULT 0,
                Hash TEXT NOT NULL DEFAULT '',
                PackageId TEXT NOT NULL,
                IsShared INTEGER NOT NULL DEFAULT 0,
                Metadata TEXT NOT NULL DEFAULT '{}',
                FOREIGN KEY (ComponentId) REFERENCES LogicalModComponents(Id) ON DELETE CASCADE,
                FOREIGN KEY (PackageId) REFERENCES PackageSources(Id)
            );

            CREATE INDEX IF NOT EXISTS idx_deployablefiles_componentid ON DeployableFiles(ComponentId);
            CREATE INDEX IF NOT EXISTS idx_deployablefiles_targetpath ON DeployableFiles(TargetPath);

            -- File Ownerships table
            CREATE TABLE IF NOT EXISTS FileOwnerships (
                Id TEXT PRIMARY KEY,
                LogicalModId TEXT NOT NULL,
                ComponentId TEXT NOT NULL,
                PackageId TEXT NOT NULL,
                DeployPath TEXT NOT NULL,
                ContentHash TEXT NOT NULL,
                TransactionId TEXT NOT NULL,
                DeployedAt TEXT NOT NULL,
                IsShared INTEGER NOT NULL DEFAULT 0,
                ReferenceCount INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (LogicalModId) REFERENCES LogicalMods(Id) ON DELETE CASCADE,
                FOREIGN KEY (ComponentId) REFERENCES LogicalModComponents(Id) ON DELETE CASCADE,
                FOREIGN KEY (PackageId) REFERENCES PackageSources(Id)
            );

            CREATE INDEX IF NOT EXISTS idx_ownerships_logicalmodid ON FileOwnerships(LogicalModId);
            CREATE INDEX IF NOT EXISTS idx_ownerships_deploypath ON FileOwnerships(DeployPath);
            CREATE INDEX IF NOT EXISTS idx_ownerships_shared ON FileOwnerships(IsShared);

            -- Archive Analysis Cache table
            CREATE TABLE IF NOT EXISTS ArchiveAnalysisCache (
                Id TEXT PRIMARY KEY,
                FilePath TEXT NOT NULL,
                FileSize INTEGER NOT NULL,
                LastModified TEXT NOT NULL,
                ContentHash TEXT NOT NULL,
                ArchiveTreeJson TEXT NOT NULL,
                DetectionResultsJson TEXT NOT NULL,
                CachedAt TEXT NOT NULL,
                LastAccessed TEXT NOT NULL,
                AccessCount INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS idx_archivecache_filepath ON ArchiveAnalysisCache(FilePath);
            CREATE INDEX IF NOT EXISTS idx_archivecache_cachedat ON ArchiveAnalysisCache(CachedAt);
            CREATE UNIQUE INDEX IF NOT EXISTS idx_archivecache_unique ON ArchiveAnalysisCache(FilePath, FileSize, LastModified);

            -- Deployment Transactions table
            CREATE TABLE IF NOT EXISTS DeploymentTransactions (
                Id TEXT PRIMARY KEY,
                SessionId TEXT NOT NULL,
                ProfileId TEXT,
                LogicalModId TEXT,
                ModId TEXT,
                ComponentId TEXT,
                Operation TEXT NOT NULL,
                Method TEXT NOT NULL,
                Status TEXT NOT NULL,
                AddedFiles TEXT NOT NULL DEFAULT '[]',
                UpdatedFiles TEXT NOT NULL DEFAULT '[]',
                RemovedFiles TEXT NOT NULL DEFAULT '[]',
                SkippedFiles TEXT NOT NULL DEFAULT '[]',
                FileHashes TEXT NOT NULL DEFAULT '{}',
                Conflicts TEXT NOT NULL DEFAULT '[]',
                StartTime TEXT NOT NULL,
                EndTime TEXT,
                ErrorMessage TEXT,
                Metadata TEXT NOT NULL DEFAULT '{}',
                FOREIGN KEY (ProfileId) REFERENCES Profiles(Id),
                FOREIGN KEY (LogicalModId) REFERENCES LogicalMods(Id),
                FOREIGN KEY (ModId) REFERENCES Mods(Id),
                FOREIGN KEY (ComponentId) REFERENCES LogicalModComponents(Id)
            );

            CREATE INDEX IF NOT EXISTS idx_transactions_sessionid ON DeploymentTransactions(SessionId);
            CREATE INDEX IF NOT EXISTS idx_transactions_profileid ON DeploymentTransactions(ProfileId);
            CREATE INDEX IF NOT EXISTS idx_transactions_logicalmodid ON DeploymentTransactions(LogicalModId);
            CREATE INDEX IF NOT EXISTS idx_transactions_modid ON DeploymentTransactions(ModId);
            CREATE INDEX IF NOT EXISTS idx_transactions_starttime ON DeploymentTransactions(StartTime DESC);

            -- 兼容性检查结果摘要：跨会话回填角标；ContentStamp 变化即视为模组内容已变更。
            -- 这两张表不设外键：模组删除后的孤儿行由读取时清理；其余关联表仍受外键约束，删除顺序必须满足约束。
            CREATE TABLE IF NOT EXISTS CompatibilityResults (
                ModId TEXT PRIMARY KEY,
                Status INTEGER NOT NULL,
                Reason INTEGER NOT NULL,
                UnitCount INTEGER NOT NULL,
                ComparedUnitCount INTEGER NOT NULL,
                HasBlockingIssues INTEGER NOT NULL,
                ReferenceSource TEXT,
                IssuesJson TEXT NOT NULL DEFAULT '[]',
                CheckedAtUtc TEXT NOT NULL,
                ContentStamp TEXT NOT NULL
            );

            -- 自动拆包 Lua 处理记录：功能关闭再开启时跳过已处理模组；ContentStamp 变化即重拆。
            -- 这两张表不设外键：模组删除后的孤儿行由读取时清理；其余关联表仍受外键约束，删除顺序必须满足约束。
            CREATE TABLE IF NOT EXISTS LuaExtractionResults (
                ModId TEXT PRIMARY KEY,
                ExtractedAtUtc TEXT NOT NULL,
                SourceCount INTEGER NOT NULL,
                BytecodeCount INTEGER NOT NULL,
                ContentStamp TEXT NOT NULL
            );

            -- 库内统一内容索引：补丁 TOC 资源条目与目录普通文件路径，按模组/补丁文件增量维护；不存载荷。
            -- 这些表不设外键：模组删除后的孤儿行由读取/写入时清理；其余关联表仍受外键约束，删除顺序必须满足约束。
            CREATE TABLE IF NOT EXISTS ModContentEntries (
                ModId TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                TypeId TEXT COLLATE NOCASE,
                ResourceId TEXT COLLATE NOCASE,
                RelativePath TEXT NOT NULL,
                DataSize INTEGER NOT NULL DEFAULT 0,
                StreamSize INTEGER NOT NULL DEFAULT 0,
                GpuSize INTEGER NOT NULL DEFAULT 0,
                UnitVersion INTEGER,
                DataOffset INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_modcontententries_mod ON ModContentEntries(ModId);
            CREATE INDEX IF NOT EXISTS idx_modcontententries_resource ON ModContentEntries(ResourceId);
            CREATE INDEX IF NOT EXISTS idx_modcontententries_type ON ModContentEntries(TypeId);
            CREATE INDEX IF NOT EXISTS idx_modcontententries_mod_path ON ModContentEntries(ModId, RelativePath, Kind);

            CREATE TABLE IF NOT EXISTS ModContentIndexStates (
                ModId TEXT PRIMARY KEY,
                Stamp TEXT NOT NULL,
                IndexedAtUtc TEXT NOT NULL,
                Warning TEXT
            );

            -- 已索引补丁主文件的文件戳：未变化直接复用 ModContentEntries 中的 TOC 条目，
            -- 冲突检测与资源引用分析跨进程共享，不再每次启动重读补丁 TOC。
            CREATE TABLE IF NOT EXISTS ModContentPatchFiles (
                ModId TEXT NOT NULL,
                RelativePath TEXT NOT NULL,
                Length INTEGER NOT NULL,
                ModifiedUtc TEXT NOT NULL,
                CreatedUtc TEXT NOT NULL,
                PRIMARY KEY (ModId, RelativePath)
            );
        ";

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);

        // 平台信息与模组保存在同一行，删除模组无需额外清理关联表。
        foreach (var (column, type) in new[]
        {
            ("PlatformId", "TEXT"), ("PlatformModId", "TEXT"), ("PlatformVersion", "TEXT"),
            ("LastUpdateCheck", "TEXT"), ("PlatformLinkJson", "TEXT")
        })
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = @Column";
            check.Parameters.AddWithValue("@Column", column);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE Mods ADD COLUMN {column} {type}";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        using (var separatorColumnCheck = connection.CreateCommand())
        {
            separatorColumnCheck.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ProfileSeparators') WHERE name = 'IsCollapsed'";
            if (Convert.ToInt64(await separatorColumnCheck.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterSeparator = connection.CreateCommand();
                alterSeparator.CommandText = "ALTER TABLE ProfileSeparators ADD COLUMN IsCollapsed INTEGER NOT NULL DEFAULT 0";
                await alterSeparator.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 插件完整性锚点：安装时记录程序集 SHA-256，启动前校验（Phase 2 安全加固）
        using (var pluginHashCheck = connection.CreateCommand())
        {
            pluginHashCheck.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Plugins') WHERE name = 'AssemblySha256'";
            if (Convert.ToInt64(await pluginHashCheck.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterPluginHash = connection.CreateCommand();
                alterPluginHash.CommandText = "ALTER TABLE Plugins ADD COLUMN AssemblySha256 TEXT";
                await alterPluginHash.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 完整性锚点补全：manifest.json（命令权限门控运行时重读清单）与混合插件命令库 DLL
        foreach (var column in new[] { "ManifestSha256", "HybridAssemblySha256" })
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Plugins') WHERE name = @Column";
            check.Parameters.AddWithValue("@Column", column);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE Plugins ADD COLUMN {column} TEXT";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 轻量列迁移：老库补列后才能读写新字段（判重指纹、平台信息等）。
        foreach (var (table, column, type) in new[]
        {
            // 极旧库的 Mods 表连 Hash 都没有：插入模组和判重索引都依赖该列，必须先补再建索引。
            ("Mods", "Hash", "TEXT"),
            ("Mods", "ContentFingerprint", "TEXT"),
            ("Mods", "Notice", "INTEGER NOT NULL DEFAULT 0"),
            ("Mods", "UserTags", "TEXT"),
            ("ProfileSeparators", "Color", "TEXT NOT NULL DEFAULT ''"),
            ("ProfileSeparators", "MemberCount", "INTEGER"),
            ("Profiles", "IsLuaGroupCollapsed", "INTEGER NOT NULL DEFAULT 0"),
            ("Profiles", "LuaSeparatorColor", "TEXT NOT NULL DEFAULT ''"),
            ("Profiles", "IsLibraryLayout", "INTEGER NOT NULL DEFAULT 0"),
            ("Profiles", "DefaultMigrationStateJson", "TEXT NOT NULL DEFAULT '{}'"),
            ("DeploymentRecords", "OptionsSnapshotJson", "TEXT"),
            ("DeploymentRecords", "DeploymentOrderIndex", "INTEGER"),
            ("DeploymentRecords", "ModVersion", "TEXT"),
            ("DeploymentRecords", "GamePath", "TEXT"),
            ("DeploymentRecords", "DeploymentOrder", "TEXT"),
            ("DeploymentRecords", "AppliedAt", "TEXT"),
            ("DeploymentFiles", "GamePath", "TEXT"),
            ("DeploymentFiles", "SourceKey", "TEXT"),
            ("DeploymentFiles", "SourceRelativePath", "TEXT"),
            ("AIProviderConfigs", "EnableThinking", "INTEGER NOT NULL DEFAULT 0"),
            ("AIProviderConfigs", "ThinkingEffort", "TEXT NOT NULL DEFAULT 'medium'"),
            ("ModContentEntries", "DataSize", "INTEGER NOT NULL DEFAULT 0"),
            ("ModContentEntries", "StreamSize", "INTEGER NOT NULL DEFAULT 0"),
            ("ModContentEntries", "GpuSize", "INTEGER NOT NULL DEFAULT 0"),
            ("ModContentEntries", "UnitVersion", "INTEGER"),
            ("ModContentEntries", "DataOffset", "INTEGER NOT NULL DEFAULT 0"),
            ("Plugins", "MaxChildProcesses", "INTEGER NOT NULL DEFAULT 0")
        })
        {
            using var check = connection.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @Column";
            check.Parameters.AddWithValue("@Column", column);
            if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 判重按内容身份取候选行，避免每次导入扫整张 Mods 表并逐行读盘；依赖上面补的 Hash/ContentFingerprint 列。
        using (var contentIndexes = connection.CreateCommand())
        {
            contentIndexes.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_mods_hash ON Mods(Hash);
                CREATE INDEX IF NOT EXISTS idx_mods_content_fingerprint ON Mods(ContentFingerprint);
                """;
            await contentIndexes.ExecuteNonQueryAsync(cancellationToken);
        }

        // 这些索引依赖本次新增的列；必须在旧库补列之后创建，不能放进上方初始 SQL。
        // 旧名 BINARY 部署索引不再创建：EnsureUpgradeEnhancementsAsync 负责迁移为 NOCASE 索引，
        // 每次启动先建旧索引再删会反复改动 schema，与主进程的删除/写入并发冲突。
        using (var deploymentIndexes = connection.CreateCommand())
        {
            deploymentIndexes.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_deploymentfiles_sourcekey ON DeploymentFiles(DeploymentId, SourceKey);
                """;
            await deploymentIndexes.ExecuteNonQueryAsync(cancellationToken);
        }

        // FTS 触发器按需创建：定义匹配时不重建，避免子进程每次启动都改动 schema。
        await EnsureModsFtsTriggersAsync(connection, cancellationToken);

        // FTS 一次性修复、NOCASE 索引换名与清单 GUID 表达式索引同样依赖上面的补列，
        // 必须在补列之后执行（段内保留表/列存在性防护，老库缺件时自愈跳过）。
        await EnsureUpgradeEnhancementsAsync(connection, cancellationToken);

        using (var checkDefault = connection.CreateCommand())
        {
            checkDefault.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Profiles') WHERE name = 'IsDefault';";
            if (Convert.ToInt64(await checkDefault.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterDefault = connection.CreateCommand();
                alterDefault.CommandText = "ALTER TABLE Profiles ADD COLUMN IsDefault INTEGER NOT NULL DEFAULT 0;";
                await alterDefault.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 十六进制字符串 JSON 避免 SQLite 有符号整数无法容纳完整的 64 位 Type ID。
        using (var checkTypes = connection.CreateCommand())
        {
            checkTypes.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = 'ResourceTypeIds';";
            if (Convert.ToInt64(await checkTypes.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterTypes = connection.CreateCommand();
                alterTypes.CommandText = "ALTER TABLE Mods ADD COLUMN ResourceTypeIds TEXT;";
                await alterTypes.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        using (var checkBsl = connection.CreateCommand())
        {
            checkBsl.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = 'BslRole';";
            if (Convert.ToInt64(await checkBsl.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterBsl = connection.CreateCommand();
                alterBsl.CommandText = "ALTER TABLE Mods ADD COLUMN BslRole INTEGER;";
                await alterBsl.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        using (var checkBslVersion = connection.CreateCommand())
        {
            checkBslVersion.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Mods') WHERE name = 'BslDetectionVersion';";
            if (Convert.ToInt64(await checkBslVersion.ExecuteScalarAsync(cancellationToken)) == 0)
            {
                using var alterBslVersion = connection.CreateCommand();
                alterBslVersion.CommandText = "ALTER TABLE Mods ADD COLUMN BslDetectionVersion INTEGER NOT NULL DEFAULT 0;";
                await alterBslVersion.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 轻量列迁移：老库的 Profiles 没有 SortOrder 列时补列，并按创建时间回填顺序
        using (var checkCommand = connection.CreateCommand())
        {
            checkCommand.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('Profiles') WHERE name = 'SortOrder';";
            var hasSortOrder = Convert.ToInt64(await checkCommand.ExecuteScalarAsync(cancellationToken)) > 0;
            if (!hasSortOrder)
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Profiles ADD COLUMN SortOrder INTEGER NOT NULL DEFAULT 0;";
                await alterCommand.ExecuteNonQueryAsync(cancellationToken);

                using var backfillCommand = connection.CreateCommand();
                backfillCommand.CommandText = @"
                    UPDATE Profiles SET SortOrder = (
                        SELECT COUNT(*) FROM Profiles p2
                        WHERE p2.CreatedAt < Profiles.CreatedAt
                           OR (p2.CreatedAt = Profiles.CreatedAt AND p2.Id < Profiles.Id));";
                await backfillCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 轻量列迁移：老库的 ProfileMods 没有 OptionsJson 列时补列。
        // 只加列、不重建表，模组行与 [Order] 保持原值，软件升级不能打乱配置文件里的模组顺序。
        using (var checkCommand = connection.CreateCommand())
        {
            checkCommand.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('ProfileMods') WHERE name = 'OptionsJson';";
            var hasOptionsJson = Convert.ToInt64(await checkCommand.ExecuteScalarAsync(cancellationToken)) > 0;
            if (!hasOptionsJson)
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE ProfileMods ADD COLUMN OptionsJson TEXT NOT NULL DEFAULT '';";
                await alterCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // 轻量列迁移：老库的审计链头没有 BaseHash 列，补列后默认从创世哈希起算。
        using (var checkCommand = connection.CreateCommand())
        {
            checkCommand.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('PluginAuditChainHeads') WHERE name = 'BaseHash';";
            var hasBaseHash = Convert.ToInt64(await checkCommand.ExecuteScalarAsync(cancellationToken)) > 0;
            if (!hasBaseHash)
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE PluginAuditChainHeads ADD COLUMN BaseHash TEXT NOT NULL DEFAULT 'GENESIS';";
                await alterCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    // 连接池按连接串隔离，Dispose 只清理本库的池，避免临时库文件被池中连接占用。
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            SqliteConnection.ClearPool(new SqliteConnection(_connectionString));
    }
}
