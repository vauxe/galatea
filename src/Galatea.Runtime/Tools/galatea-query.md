Pass `{"sql":"SELECT ..."}` to run one read-only SQLite query over the Session store.

```sql
sessions(id, parent_id, root_id, origin_turn_id, title, selector, head_id, settings, spent, budget, closed, created_at, needs_recovery, last_activity_at, first_user_id, parent_reported_id, auto_close, activated_tools)
messages(seq, id, session_id, parent_id, client_id, client_digest, non_interactive, origin_id, queued, kind, has_error, body, created_at, first_user_id, last_background_id, background_task_id, last_todo_id, run_state, answer_id, attempts)
messages_fts(body_text)  -- FTS5 trigram index, rowid = messages.seq
tasks(id, session_id, turn_id, call_id, name, arguments, state, done, output, facts, started_at, finished_at)
worktrees(id, owner_session_id, repo_root, path, base_commit, state, diff_summary, created_at, updated_at)
```

Use `$workdir` for the working directory and `json_extract(spent, '$.input')` for input token usage.
`$session_id` and `$workdir` are bound to the current Session. Use `contains_ci(text, literal)`
for short or Unicode case-insensitive substrings, or `text REGEXP pattern` for a non-backtracking regex.
The read-only allowlist includes `json_each`, `json_tree`, `json_valid`, `octet_length`, `format`,
and window functions such as `row_number`, `lag`, and `lead`. BLOB results are rejected.
Up to two calls run at once. Each call has two seconds, including time spent waiting for a reader. Read `columns`, `rows` and `truncated` in the inline
JSON result (200 complete rows, 30,000 UTF-16 code units by default). Select specific columns or use
`substr` to page long bodies. For a forked Skill, filter the active branch by `json_extract(m.body, '$.Result[0]')`.

```sql
SELECT id, kind FROM messages
WHERE session_id = $session_id AND queued = 0 ORDER BY seq DESC LIMIT 20;

SELECT m.id, j.key FROM messages m CROSS JOIN json_each(m.body) j
WHERE m.session_id = $session_id AND json_valid(m.body);

SELECT m.id, m.session_id FROM messages_fts JOIN messages m ON m.seq = messages_fts.rowid
WHERE messages_fts MATCH '"timeout" OR "retry"' LIMIT 20;

WITH RECURSIVE branch(id) AS (
  SELECT head_id FROM sessions WHERE id = $session_id
  UNION ALL SELECT m.parent_id FROM messages m JOIN branch b ON m.id = b.id
)
SELECT m.id, m.kind FROM branch b JOIN messages m ON m.id = b.id ORDER BY m.seq DESC;

SELECT session_id, count(*) AS unfinished FROM tasks WHERE done = 0 GROUP BY session_id;
```
