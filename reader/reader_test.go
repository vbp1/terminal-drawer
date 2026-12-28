package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func put(t *testing.T, path, data string) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte(data), 0600); err != nil {
		t.Fatal(err)
	}
}
func TestJournal(t *testing.T) {
	path := filepath.Join(t.TempDir(), "journal")
	for _, tt := range []struct {
		line string
		free bool
		want result
	}{
		{`{"type":"assistant","uuid":"1","message":{"stop_reason":"end_turn"}}`, false, result{"done", "1"}},
		{`{"type":"assistant","uuid":"2","isApiErrorMessage":true,"apiError":"usage_limit_reached"}`, false, result{"limit", "2"}},
		{`{"type":"user"}`, false, idle},
		{`{"kind":"tool_call","tool":"request_user_input","ts":42}`, true, result{"question", "42"}},
		{`{"kind":"tool_result","tool":"request_user_input"}`, true, idle},
		{`{"kind":"turn_end","status":"error","ts":"now"}`, true, result{"error", "now"}},
	} {
		data := tt.line + "\n" + strings.Repeat(" ", 32768) + tt.line + "\n" + strings.Repeat("!", 65536)
		put(t, path, data)
		got, err := lastResult(path, tt.free, int64(len(data)))
		if err != nil || got != tt.want {
			t.Fatalf("%s: %v %v", tt.line, got, err)
		}
	}
	put(t, path, "broken\n")
	if _, err := lastResult(path, true, 7); err == nil {
		t.Fatal("malformed complete line accepted")
	}
}
func TestTitle(t *testing.T) {
	p := filepath.Join(t.TempDir(), "title")
	var tr title
	data := `{"type":"ai-title","aiTitle":"A","sessionId":"x"}` + "\n" + `{"type":"custom-title","customTitle":"B","sessionId":"x"}`
	for _, v := range []struct{ data, want string }{{data, "A"}, {data + "\n", "B"}, {"", ""}} {
		put(t, p, v.data)
		got, err := tr.update(p, "x")
		if got != v.want || err != nil {
			t.Fatal(got, err)
		}
	}
}
func TestHistory(t *testing.T) {
	path := filepath.Join(t.TempDir(), "history.sqlite")
	var c codexClient
	defer func() {
		if err := c.disconnect(); err != nil {
			t.Error(err)
		}
	}()
	ctx := context.Background()
	for _, st := range []string{"failed", "completed"} {
		db, err := sql.Open("sqlite3", path+".next")
		if err != nil {
			t.Fatal(err)
		}
		if _, err = db.Exec("CREATE TABLE thread_turns(thread_id,turn_id,status,rollout_ordinal); INSERT INTO thread_turns VALUES('x','1',?,1)", st); err != nil {
			t.Fatal(err)
		}
		if err = db.Close(); err != nil {
			t.Fatal(err)
		}
		if err = os.Rename(path+".next", path); err != nil {
			t.Fatal(err)
		}
		if err = c.history(ctx, path); err != nil {
			t.Fatal(err)
		}
		var th thread
		th.Status.Type = "idle"
		state, turn, err := codexState(ctx, "x", th, c.stmt)
		if err != nil || turn != "1" || state != map[string]string{"failed": "error", "completed": "done"}[st] {
			t.Fatal(state, turn, err)
		}
		th.Status.ActiveFlags = []string{"waitingOnApproval"}
		if s, _, err := codexState(ctx, "x", th, nil); err != nil || s != "approval" {
			t.Fatal(s, err)
		}
	}
}
func TestFreehand(t *testing.T) {
	old := home
	home = t.TempDir()
	defer func() { home = old }()
	t.Setenv("XDG_RUNTIME_DIR", home)
	root := filepath.Join(home, "freehand-live")
	if err := os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	const id = "20261201-010101-abcdef"
	put(t, filepath.Join(home, ".freehand/sessions", id, "log/journal.jsonl"), `{"kind":"tool_call","tool":"request_user_input","ts":1}`+"\n")
	for _, status := range []string{"busy", "idle"} {
		sock, err := net.Listen("unix", filepath.Join(root, status+".sock"))
		if err != nil {
			t.Fatal(err)
		}
		defer func() {
			if err := sock.Close(); err != nil {
				t.Error(err)
			}
		}()
		go func() {
			conn, err := sock.Accept()
			if err != nil {
				t.Error(err)
				return
			}
			defer func() {
				if err := conn.Close(); err != nil {
					t.Error(err)
				}
			}()
			var q map[string]string
			if err = json.NewDecoder(conn).Decode(&q); err != nil || q["op"] != "info" {
				t.Error(q, err)
				return
			}
			if err = json.NewEncoder(conn).Encode(map[string]string{"session": id, "name": status, "status": status, "cwd": home}); err != nil {
				t.Error(err)
			}
		}()
	}
	var f freeReader
	var r report
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	f.scan(ctx, &r)
	if len(r.Issues) != 0 || len(r.Sessions) != 1 || r.Sessions[0].State != "question" || r.Sessions[0].Titles[0] != "𝓯 busy" {
		t.Fatal(r)
	}
}

func TestClaudeStartAndReplacement(t *testing.T) {
	old := home
	home = t.TempDir()
	defer func() { home = old }()
	const id = "11111111-2222-3333-4444-555555555555"
	path := filepath.Join(home, ".claude/projects/project", id+".jsonl")
	log := filepath.Join(home, ".claude/state/session-journal/events.jsonl")
	c := claudeReader{results: resultCache{}}
	s := session{}
	v := claudeRecord{PID: 123, SessionID: id, Status: "idle"}
	tr := title{}
	if err := c.row(&s, v, &tr); err != errPendingStart {
		t.Fatal(err)
	}
	event := func(path string) string {
		b, err := json.Marshal(map[string]any{"session_id": id, "pid": 123, "ev": "start", "transcript_path": path})
		if err != nil {
			t.Fatal(err)
		}
		return string(b) + "\n"
	}
	put(t, log, event(path))
	put(t, path, `{"type":"assistant","message":{"stop_reason":"end_turn"},"uuid":"ok"}`+"\n")
	if err := c.row(&s, v, &tr); err != nil || s.State != "done" || s.Turn != "ok" {
		t.Fatal(s, err)
	}
	put(t, log, event(path)+event(filepath.Join(home, "other.jsonl")))
	if err := c.row(&s, v, &tr); err != errInvalid {
		t.Fatal(err)
	}
}
