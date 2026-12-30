using Microsoft.Data.Sqlite;

namespace Lumi.Infrastructure.Persistence;

/// <summary>
/// schema 版本管理：依序執行的 migration，第 N 個元素把資料庫從 N 版升到 N+1 版。
/// 只能往後加新的 migration，已發布的不能改。
/// </summary>
internal static class SqliteSchema
{
    private static readonly string[] Migrations =
    [
        // 1：對話與訊息
        """
        CREATE TABLE conversations (
          id          TEXT PRIMARY KEY,
          title       TEXT NOT NULL,
          created_at  TEXT NOT NULL,
          updated_at  TEXT NOT NULL
        );
        CREATE INDEX ix_conversations_updated ON conversations(updated_at);

        CREATE TABLE messages (
          id              TEXT PRIMARY KEY,
          conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
          seq             INTEGER NOT NULL,
          role            TEXT NOT NULL,
          status          TEXT NOT NULL,
          model_id        TEXT,
          content_json    TEXT NOT NULL,
          input_tokens    INTEGER,
          output_tokens   INTEGER,
          cache_creation_input_tokens INTEGER,
          cache_read_input_tokens     INTEGER,
          created_at      TEXT NOT NULL,
          UNIQUE (conversation_id, seq)
        );
        """,

        // 2：訊息多了 role = 'tool'、內容多了 tool_use／tool_result 區塊（M3）。結構沒有變，
        // 只升版本號——讓 M3 之前的程式明確拒絕開啟，而不是讀到不認得的角色讀到一半壞掉。
        "SELECT 1;",

        // 3：對話的上下文項目（M4：使用者加入的檔案、資料夾、圖片）。同一對話裡相同種類與路徑只會有一列。
        // 之後的內容區塊（ContextBlock、ImageBlock）也在這個版本：舊版程式不認得，所以要擋。
        """
        CREATE TABLE conversation_context (
          id                     TEXT PRIMARY KEY,
          conversation_id        TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
          kind                   TEXT NOT NULL,
          path                   TEXT NOT NULL,
          display_name           TEXT NOT NULL,
          added_at               TEXT NOT NULL,
          embedded_in_message_id TEXT,
          UNIQUE (conversation_id, kind, path)
        );
        CREATE INDEX ix_conversation_context_conversation ON conversation_context(conversation_id, added_at);
        """,

        // 4：搜尋用的文字（M9 9A）。messages.search_text 是訊息的文字區塊（SearchTextExtractor），只給搜尋用；
        // 舊訊息是 '' ，由 SearchTextBackfill 在啟動後補上。app_meta 是小的 key-value 表，目前只記「已補完」旗標。
        """
        ALTER TABLE messages ADD COLUMN search_text TEXT NOT NULL DEFAULT '';

        CREATE TABLE app_meta (
          key   TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );
        """,

        // 5：提醒與排程（M10 10D）。時間欄位一律存 UTC（固定格式，字串排序就是時間排序）；
        // trigger_json／action_json 是多型 JSON（判別欄位 type），欄位名稱與舊版 schedules.json 相同。
        // 列舉存數字（與舊版相同）；created_by 存 "Agent"／"User"。
        """
        CREATE TABLE scheduled_items (
          id            TEXT PRIMARY KEY,
          kind          INTEGER NOT NULL,
          title         TEXT NOT NULL,
          message       TEXT NOT NULL,
          trigger_json  TEXT NOT NULL,
          time_zone_id  TEXT NOT NULL,
          action_json   TEXT NOT NULL,
          status        INTEGER NOT NULL,
          enabled       INTEGER NOT NULL,
          next_fire_at  TEXT,
          last_fire_at  TEXT,
          created_by    TEXT NOT NULL,
          created_at    TEXT NOT NULL
        );
        CREATE INDEX ix_scheduled_items_due ON scheduled_items(status, enabled, next_fire_at);
        """,

        // 6：長期記憶（M14 14A）。id 用 AUTOINCREMENT，刪除後不重用（顯示與工具參數用 m<id>）。
        // source_conversation_id 只供參考，刻意不設外鍵：刪除對話不刪記憶。時間存 UTC 固定格式，到期日存 yyyy-MM-dd。
        """
        CREATE TABLE memories (
          id                     INTEGER PRIMARY KEY AUTOINCREMENT,
          content                TEXT NOT NULL,
          category               INTEGER NOT NULL,
          source                 INTEGER NOT NULL,
          source_conversation_id TEXT,
          created_at             TEXT NOT NULL,
          updated_at             TEXT NOT NULL,
          expires_at             TEXT
        );
        """,

        // 7：每則使用者／工具結果訊息送出時附的模式指示（ChatMessage.TurnSuffix）。存起來之後原樣送回，
        // 歷史才是只往後加（Anthropic 的 thinking 區塊簽章綁定它之前的全部內容）。舊訊息是 NULL＝當時沒存，之後也不補。
        "ALTER TABLE messages ADD COLUMN turn_suffix TEXT;",

        // 8：這則對話第一次送出時的 system prompt。整則對話都送它，中途變動改以訊息附加（SystemPromptUpdate），
        // 因為 thinking 區塊簽章綁定 system。舊對話是 NULL＝下一次送出時才記。
        "ALTER TABLE conversations ADD COLUMN system_prompt TEXT;",

        // 9：這則對話第一次送出時凍結的工具定義（ToolSnapshotJson）。工具清單中途改變會讓 thinking 簽章失效，
        // 所以整則對話都送它（M15）。舊對話是 NULL＝下一次送出時才記。
        "ALTER TABLE conversations ADD COLUMN tool_snapshot TEXT;",

        // 10：MCP 伺服器最近一次列出的工具（M16）。伺服器沒連上時，工具清單頁照樣顯示。
        """
        CREATE TABLE mcp_tool_cache (
          server_id  TEXT PRIMARY KEY,
          tools_json TEXT NOT NULL,
          updated_at TEXT NOT NULL
        );
        """,

        // 11：上下文壓縮紀錄（M22）。kind 是 'tool_results'（第一層）或 'summary'（第二層）；upto_seq 以前的訊息已整理。
        // at_seq 是整理當下對話最後一則訊息的 seq（之前回報的 token 用量不再代表請求大小）；
        // token 欄位是摘要那次呼叫的用量（第一層為 NULL），計入對話與本月用量。
        """
        CREATE TABLE conversation_compactions (
          id              TEXT PRIMARY KEY,
          conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
          kind            TEXT NOT NULL,
          upto_seq        INTEGER NOT NULL,
          summary         TEXT,
          model_id        TEXT,
          created_at      TEXT NOT NULL,
          at_seq          INTEGER NOT NULL DEFAULT 0,
          input_tokens    INTEGER,
          output_tokens   INTEGER,
          cache_creation_input_tokens INTEGER,
          cache_read_input_tokens     INTEGER
        );
        CREATE INDEX ix_conversation_compactions_conversation ON conversation_compactions(conversation_id, created_at);
        """,
        // 12：每次 API 請求的用量與費用、使用習慣提示紀錄（M23）。conversation_id 刻意不設外鍵：刪除對話不刪費用，
        // 重新產生、清除內容也不會讓已經花掉的錢消失。時間存 UTC 固定格式；cost_usd 與 price_snapshot_json 為 NULL＝當時未設定單價。
        """
        CREATE TABLE request_usage (
          id                          TEXT PRIMARY KEY,
          created_at                  TEXT NOT NULL,
          conversation_id             TEXT,
          purpose                     TEXT NOT NULL,
          mode                        TEXT NOT NULL,
          model_setting_id            TEXT,
          model_id                    TEXT NOT NULL,
          connection_name             TEXT NOT NULL,
          input_tokens                INTEGER NOT NULL,
          output_tokens               INTEGER NOT NULL,
          cache_creation_input_tokens INTEGER NOT NULL,
          cache_read_input_tokens     INTEGER NOT NULL,
          usage_estimated             INTEGER NOT NULL DEFAULT 0,
          price_snapshot_json         TEXT,
          cost_usd                    REAL,
          tool_definition_tokens      INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_request_usage_created ON request_usage(created_at);
        CREATE INDEX ix_request_usage_conversation ON request_usage(conversation_id, created_at);

        CREATE TABLE usage_hints (
          id              TEXT PRIMARY KEY,
          rule            TEXT NOT NULL,
          conversation_id TEXT,
          created_at      TEXT NOT NULL,
          outcome         TEXT NOT NULL
        );
        CREATE INDEX ix_usage_hints_created ON usage_hints(created_at);
        CREATE INDEX ix_usage_hints_rule ON usage_hints(rule, conversation_id);
        """,

        // 13：排程跑 prompt（M24）。conversations.kind 區分一般對話與排程執行的紀錄；
        // scheduled_runs 記每次執行的狀態。schedule_id 刻意不設外鍵（刪排程時可以選擇保留紀錄，schedule_title 是當時名稱的快照）；
        // conversation_id 隨對話刪除一併刪（保留上限清理、刪除紀錄都經過 ConversationDeletionService）。「錯過」沒有對話，conversation_id 是 NULL。
        // 時間存 UTC 固定格式；trigger／status 存小寫底線字串。
        """
        ALTER TABLE conversations ADD COLUMN kind TEXT NOT NULL DEFAULT 'chat';

        CREATE TABLE scheduled_runs (
          id              TEXT PRIMARY KEY,
          schedule_id     TEXT NOT NULL,
          schedule_title  TEXT NOT NULL,
          conversation_id TEXT REFERENCES conversations(id) ON DELETE CASCADE,
          planned_at      TEXT NOT NULL,
          started_at      TEXT,
          finished_at     TEXT,
          trigger         TEXT NOT NULL,
          status          TEXT NOT NULL,
          failure_text    TEXT,
          read_at         TEXT
        );
        CREATE INDEX ix_scheduled_runs_schedule ON scheduled_runs(schedule_id, planned_at);
        CREATE INDEX ix_scheduled_runs_unread ON scheduled_runs(read_at);
        CREATE INDEX ix_scheduled_runs_conversation ON scheduled_runs(conversation_id);
        """,

        // 14：研究本（M35）。一則對話一本（conversation_id UNIQUE），隨對話刪除；版本存全文（goal、protected_json 跟著每一版）。
        // context_note_suggestions 記 suggest_context_note 建議過哪些對話。kind 存小寫底線字串；時間存 UTC 固定格式。
        """
        CREATE TABLE context_notes (
          id                      TEXT PRIMARY KEY,
          conversation_id         TEXT NOT NULL UNIQUE REFERENCES conversations(id) ON DELETE CASCADE,
          goal                    TEXT NOT NULL,
          auto_organize           INTEGER NOT NULL DEFAULT 1,
          current_version         INTEGER NOT NULL DEFAULT 0,
          scribed_upto_seq        INTEGER NOT NULL DEFAULT 0,
          scribed_upto_message_id TEXT,
          goal_hint               TEXT,
          created_at              TEXT NOT NULL,
          updated_at              TEXT NOT NULL
        );

        CREATE TABLE context_note_revisions (
          id              TEXT PRIMARY KEY,
          note_id         TEXT NOT NULL REFERENCES context_notes(id) ON DELETE CASCADE,
          version         INTEGER NOT NULL,
          kind            TEXT NOT NULL,
          goal            TEXT NOT NULL,
          content         TEXT NOT NULL,
          protected_json  TEXT NOT NULL DEFAULT '[]',
          trigger_excerpt TEXT,
          restored_count  INTEGER NOT NULL DEFAULT 0,
          created_at      TEXT NOT NULL,
          UNIQUE (note_id, version)
        );
        CREATE INDEX ix_context_note_revisions_note ON context_note_revisions(note_id, version);

        CREATE TABLE context_note_suggestions (
          conversation_id TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
          suggested_at    TEXT NOT NULL,
          dismissed_at    TEXT
        );
        """,

        // 15：支線（M36）。支線本身是一則 conversations.kind = 'branch' 的對話；這張表記上一層、主線、層數、分岔位置、狀態與摘要。
        // fork_message_id 不設外鍵（上一層重新產生可能移除那則）。外鍵只刪這張表的列，不刪支線的對話：刪除一律經過 ConversationDeletionService，它先刪支線。
        // status 存 active／merged／abandoned；時間存 UTC 固定格式。
        """
        CREATE TABLE conversation_branches (
          conversation_id      TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
          parent_id            TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
          root_id              TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
          depth                INTEGER NOT NULL,
          fork_message_id      TEXT NOT NULL,
          fork_excerpt         TEXT NOT NULL,
          fork_message_at      TEXT NOT NULL,
          quote                TEXT,
          status               TEXT NOT NULL,
          summary              TEXT,
          delivered_message_id TEXT,
          created_at           TEXT NOT NULL,
          ended_at             TEXT
        );
        CREATE INDEX ix_conversation_branches_parent ON conversation_branches(parent_id, created_at);
        CREATE INDEX ix_conversation_branches_root ON conversation_branches(root_id, created_at);
        """,

        // 16：釘選對話（FT-10）。pinned_at 存 UTC 固定格式；NULL＝沒有釘選。
        "ALTER TABLE conversations ADD COLUMN pinned_at TEXT;",
    ];

    public static int LatestVersion => Migrations.Length;

    public static void Migrate(SqliteConnection connection)
    {
        Execute(connection, "PRAGMA journal_mode=WAL;");
        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);");

        using var transaction = connection.BeginTransaction();
        var current = ReadVersion(connection, transaction);
        if (current > LatestVersion)
            throw new DatabaseTooNewException(current, LatestVersion);

        for (var version = current; version < LatestVersion; version++)
            Execute(connection, Migrations[version], transaction);

        if (current != LatestVersion)
        {
            Execute(connection, "DELETE FROM schema_version;", transaction);
            Execute(connection, $"INSERT INTO schema_version (version) VALUES ({LatestVersion});", transaction);
        }
        transaction.Commit();
    }

    public static int ReadVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT MAX(version) FROM schema_version;";
        var result = command.ExecuteScalar();
        return result is long version ? (int)version : 0;
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
