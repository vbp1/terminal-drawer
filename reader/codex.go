package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"github.com/gorilla/websocket"
	_ "github.com/mattn/go-sqlite3"
	"net"
	"net/url"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"
)

type thread struct {
	Cwd, Name            string
	CanAcceptDirectInput bool
	Source               json.RawMessage
	Status               struct {
		Type        string
		ActiveFlags []string
	}
}
type cachedThread struct {
	t       thread
	checked time.Time
}
type codexClient struct {
	conn   *websocket.Conn
	db     *sql.DB
	dbFile os.FileInfo
	stmt   *sql.Stmt
	seq    int
	idle   map[string]cachedThread
	subs   map[string]bool
}

func (c *codexClient) disconnect() (err error) {
	if c.conn != nil {
		err = c.conn.Close()
	}
	err = errors.Join(err, c.closeDB())
	*c = codexClient{}
	return err
}

type rpcError struct{}

func (rpcError) Error() string { return "Codex RPC failed" }
func (c *codexClient) call(ctx context.Context, method string, params any, result any) error {
	c.seq++
	deadline, _ := ctx.Deadline()
	if err := c.conn.SetWriteDeadline(deadline); err != nil {
		return err
	}
	if err := c.conn.WriteJSON(map[string]any{"id": c.seq, "method": method, "params": params}); err != nil {
		return err
	}
	if err := c.conn.SetReadDeadline(deadline); err != nil {
		return err
	}
	for {
		var reply struct {
			ID            int
			Result, Error json.RawMessage
		}
		if err := c.conn.ReadJSON(&reply); err != nil {
			return err
		}
		if reply.ID != c.seq {
			continue
		}
		if reply.Error != nil {
			return rpcError{}
		}
		if len(reply.Result) == 0 {
			return errInvalid
		}
		if result == nil {
			return nil
		}
		return json.Unmarshal(reply.Result, result)
	}
}
func (c *codexClient) open(ctx context.Context, path string) error {
	dial := websocket.Dialer{NetDialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, "unix", path)
	}}
	ws, resp, err := dial.DialContext(ctx, "ws://localhost/", nil)
	if err != nil {
		if resp != nil {
			err = errors.Join(err, resp.Body.Close())
		}
		return err
	}
	c.conn = ws
	ws.SetReadLimit(8388608)
	if err = c.call(ctx, "initialize", map[string]any{"clientInfo": map[string]string{"name": "terminal-drawer", "version": "1"}}, nil); err != nil {
		return err
	}
	return ws.WriteJSON(map[string]string{"method": "initialized"})
}
func (c *codexClient) list(ctx context.Context) ([]string, error) {
	var ids []string
	params := map[string]any{"limit": 100}
	for {
		var page struct {
			Data       []string
			NextCursor *string
		}
		if err := c.call(ctx, "thread/loaded/list", params, &page); err != nil {
			return nil, err
		}
		if page.Data == nil {
			return nil, errInvalid
		}
		ids = append(ids, page.Data...)
		if page.NextCursor == nil {
			return ids, nil
		}
		params["cursor"] = *page.NextCursor
	}
}
func (c *codexClient) sessions(ctx context.Context, r *report) (map[string]thread, error) {
	ids, err := c.list(ctx)
	if err != nil {
		return nil, err
	}
	now := time.Now()
	idle := map[string]cachedThread{}
	subs := map[string]bool{}
	records := map[string]thread{}
	for _, id := range ids {
		if !uuid.MatchString(id) {
			r.problem("Codex", "thread ID", errInvalid)
			continue
		}
		if c.subs[id] {
			subs[id] = true
			continue
		}
		if prev, ok := c.idle[id]; ok && now.Sub(prev.checked) < 5*time.Second {
			idle[id] = prev
			records[id] = prev.t
			continue
		}
		var msg struct{ Thread thread }
		err := c.call(ctx, "thread/read", map[string]any{"threadId": id, "includeTurns": false}, &msg)
		if err != nil && !errors.Is(err, rpcError{}) {
			return nil, err
		}
		t := msg.Thread
		if err == nil && len(t.Source) > 0 && t.Source[0] == '{' {
			var src map[string]json.RawMessage
			if err = json.Unmarshal(t.Source, &src); err != nil {
				return nil, err
			}
			if _, ok := src["subAgent"]; ok {
				subs[id] = true
				continue
			}
		}
		if err != nil || t.Status.Type == "" || t.Cwd == "" {
			if err == nil {
				err = errInvalid
			}
			r.problem("Codex", "thread/read", err)
			records[id] = thread{}
			continue
		}
		if t.Status.Type == "idle" && len(t.Status.ActiveFlags) == 0 {
			idle[id] = cachedThread{t, now}
		}
		records[id] = t
	}
	c.subs, c.idle = subs, idle
	return records, nil
}
func codexState(ctx context.Context, id string, t thread, stmt *sql.Stmt) (string, string, error) {
	flags := t.Status.ActiveFlags
	switch {
	case slices.Contains(flags, "waitingOnUserInput"):
		return "question", "", nil
	case slices.Contains(flags, "waitingOnApproval"):
		return "approval", "", nil
	case t.Status.Type == "active":
		return "work", "", nil
	}
	var turn, status string
	err := stmt.QueryRowContext(ctx, id).Scan(&turn, &status)
	if err != nil && !errors.Is(err, sql.ErrNoRows) {
		return "", "", err
	}
	if t.Status.Type == "systemError" {
		if err != nil {
			turn = "system"
		}
		return "error", turn, nil
	}
	if err != nil || t.Status.Type != "idle" {
		return "idle", "", nil
	}
	state := map[string]string{"failed": "error", "completed": "done", "interrupted": "stopped", "inProgress": "idle"}[status]
	if state == "" {
		return "", "", errInvalid
	}
	return state, turn, nil
}
func (c *codexClient) closeDB() (err error) {
	if c.stmt != nil {
		err = c.stmt.Close()
		c.stmt = nil
	}
	if c.db != nil {
		err = errors.Join(err, c.db.Close())
		c.db = nil
	}
	c.dbFile = nil
	return err
}
func (c *codexClient) history(ctx context.Context, path string) error {
	fi, err := os.Stat(path)
	if err != nil {
		return errors.Join(err, c.closeDB())
	}
	if c.dbFile != nil && os.SameFile(fi, c.dbFile) {
		return nil
	}
	if err = c.closeDB(); err != nil {
		return err
	}
	uri := url.URL{Scheme: "file", Path: path, RawQuery: "mode=ro&_busy_timeout=1000"}
	c.db, err = sql.Open("sqlite3", uri.String())
	if err != nil {
		return err
	}
	c.stmt, err = c.db.PrepareContext(ctx, "SELECT turn_id,status FROM thread_turns WHERE thread_id=? ORDER BY rollout_ordinal DESC LIMIT 1")
	if err != nil {
		return errors.Join(err, c.closeDB())
	}
	c.dbFile = fi
	return nil
}
func (c *codexClient) scan(ctx context.Context, r *report) {
	root := os.Getenv("CODEX_HOME")
	if root == "" {
		root = filepath.Join(home, ".codex")
	}
	path := filepath.Join(root, "app-server-control/app-server-control.sock")
	if _, err := os.Stat(path); err != nil {
		if e := c.disconnect(); e != nil {
			r.problem("Codex", "disconnect", e)
		}
		if !os.IsNotExist(err) {
			r.problem("Codex", "socket", err)
		}
		return
	}
	if c.conn == nil {
		if err := c.open(ctx, path); err != nil {
			r.problem("Codex", "connect", err)
			if e := c.disconnect(); e != nil {
				r.problem("Codex", "disconnect", e)
			}
			return
		}
	}
	records, err := c.sessions(ctx, r)
	if err != nil {
		r.problem("Codex", "sessions", err)
		if e := c.disconnect(); e != nil {
			r.problem("Codex", "disconnect", e)
		}
		return
	}
	err = c.history(ctx, filepath.Join(root, "thread_history_1.sqlite"))
	if err != nil {
		r.problem("Codex", "history", err)
	}
	for id, t := range records {
		s := session{Id: "codex@wsl/" + id, Thread: id, Agent: "Codex", Titles: []string{}, cwd: t.Cwd}
		if err != nil || t.Cwd == "" {
			s.unavailable()
		} else {
			name := filepath.Base(t.Cwd)
			if t.Cwd == "/" {
				name = ""
			}
			topic := strings.Join(slices.DeleteFunc([]string{t.Name, name}, func(s string) bool { return s == "" }), " | ")
			if topic == "" {
				topic = "Codex"
			}
			s.Topic = topic
			if t.Name != "" && t.CanAcceptDirectInput {
				s.Titles = append(s.Titles, topic)
				for _, ch := range "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏" {
					s.Titles = append(s.Titles, string(ch)+" "+topic)
				}
				for _, ch := range "!." {
					s.Titles = append(s.Titles, "[ "+string(ch)+" ] Action Required | "+topic)
				}
			}
			var stateErr error
			s.State, s.Turn, stateErr = codexState(ctx, id, t, c.stmt)
			if stateErr != nil {
				r.problem("Codex", "turn", stateErr)
				s.unavailable()
			}
		}
		r.Sessions = append(r.Sessions, s)
	}
}
