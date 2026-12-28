package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"net"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"syscall"
	"time"
)

type freeReader struct {
	results resultCache
	titles  map[string]freeTitle
}
type freeTitle struct {
	stamp revision
	text  string
}
type freeRecord struct {
	Session, Status, Cwd, Name string
	Accepts                    json.RawMessage `json:"accepts_next"`
	Error                      json.RawMessage
	pid                        int
	start                      string
	priority                   int
}

var freeID = regexp.MustCompile("^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}$")

func describe(ctx context.Context, path string) (_ *freeRecord, retErr error) {
	sub, cancel := context.WithTimeout(ctx, 4*time.Second)
	defer cancel()
	conn, err := (&net.Dialer{Timeout: 3 * time.Second}).DialContext(sub, "unix", path)
	if os.IsNotExist(err) || errors.Is(err, syscall.ENOENT) || errors.Is(err, syscall.ECONNREFUSED) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	defer func() {
		if e := conn.Close(); e != nil {
			retErr = errors.Join(retErr, e)
		}
	}()
	deadline, _ := sub.Deadline()
	if err = conn.SetDeadline(deadline); err != nil {
		return nil, err
	}
	raw, err := conn.(*net.UnixConn).SyscallConn()
	if err != nil {
		return nil, err
	}
	var cred *syscall.Ucred
	if e := raw.Control(func(fd uintptr) {
		cred, err = syscall.GetsockoptUcred(int(fd), syscall.SOL_SOCKET, syscall.SO_PEERCRED)
	}); e != nil {
		return nil, e
	}
	if err != nil {
		return nil, err
	}
	if int(cred.Uid) != os.Getuid() {
		return nil, os.ErrPermission
	}
	v := freeRecord{pid: int(cred.Pid)}
	v.start, err = generation(v.pid)
	if err != nil {
		return nil, err
	}
	if err = json.NewEncoder(conn).Encode(map[string]string{"op": "info"}); err != nil {
		return nil, err
	}
	line, err := bufio.NewReaderSize(conn, 65537).ReadSlice('\n')
	if err != nil {
		return nil, err
	}
	if err = json.Unmarshal(line, &v); err != nil {
		return nil, err
	}
	if v.Status == "closed" {
		var obj map[string]any
		if err = json.Unmarshal(line, &obj); err != nil {
			return nil, err
		}
		if len(obj) == 1 {
			return nil, nil
		}
	}
	if v.Error != nil || v.Cwd == "" || !freeID.MatchString(v.Session) {
		return nil, errInvalid
	}
	switch v.Status {
	case "idle":
	case "busy":
		v.priority = 2
	case "background":
		v.priority = 4
	default:
		return nil, errInvalid
	}
	switch string(v.Accepts) {
	case "", "false":
	case "true":
		v.priority++
	default:
		return nil, errInvalid
	}
	return &v, nil
}
func clip(name string) string {
	r := []rune(name)
	if len(r) <= 80 {
		return name
	}
	r = r[:79]
	for i := len(r) - 1; i > 40; i-- {
		if r[i] == ' ' {
			r = r[:i]
			break
		}
	}
	return strings.TrimRight(string(r), " ,;:-") + "…"
}

var control = regexp.MustCompile(`\x1b\[[0-9;?<>=]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[()][A-Z0-9]|[\x00-\x08\x0b-\x1f\x7f]`)
var c1 = regexp.MustCompile(`[\x80-\x9f]`)

func firstTitle(path string) (string, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return "", err
	}
	var obj struct {
		Items []struct {
			Role    string
			Content any
		}
	}
	if bytes.HasPrefix(bytes.TrimSpace(data), []byte("[")) {
		err = json.Unmarshal(data, &obj.Items)
	} else {
		err = json.Unmarshal(data, &obj)
	}
	if err != nil {
		return "", err
	}
	if obj.Items == nil {
		return "", errInvalid
	}
	for _, m := range obj.Items {
		if m.Role != "user" {
			continue
		}
		var text string
		switch v := m.Content.(type) {
		case string:
			text = v
		case []any:
			var sb strings.Builder
			for _, part := range v {
				if p, ok := part.(map[string]any); ok {
					if t, ok := p["text"].(string); ok {
						sb.WriteString(t)
					}
				}
			}
			text = sb.String()
		case nil:
		default:
			return "", errInvalid
		}
		if i := strings.LastIndex(text, "</context>"); i >= 0 {
			text = text[i+10:]
		}
		text, _, _ = strings.Cut(strings.TrimSpace(text), "\n")
		return clip(strings.TrimSuffix(text, "\r")), nil
	}
	return "", nil
}
func (f *freeReader) row(s *session, v *freeRecord) error {
	var err error
	s.Pane, err = pane(v.pid, v.start)
	if err != nil {
		return err
	}
	dir := filepath.Join(home, ".freehand/sessions", v.Session)
	name := v.Name
	if name == "" {
		path := filepath.Join(dir, "transcript.json")
		fi, err := os.Stat(path)
		if err == nil {
			t := f.titles[path]
			if t.stamp != rev(fi) {
				t.text, err = firstTitle(path)
				if err != nil {
					return err
				}
				t.stamp = rev(fi)
				if len(f.titles) >= 32 {
					clear(f.titles)
				}
				f.titles[path] = t
			}
			name = t.text
		} else if !os.IsNotExist(err) {
			return err
		}
	}
	name = clip(c1.ReplaceAllString(strings.Join(strings.Fields(control.ReplaceAllString(name, "")), " "), ""))
	if name == "" {
		name = "Freehand"
	}
	s.Titles = []string{"𝓯 " + name, "𝓯 ? " + name}
	res, err := f.results.read(filepath.Join(dir, "log/journal.jsonl"), true)
	if err != nil {
		return err
	}
	if v.Status != "idle" && res.state != "question" {
		res = result{"work", ""}
	} else if v.Status == "idle" && res.state == "question" {
		res = idle
	}
	s.State, s.Turn = res.state, res.turn
	return nil
}
func (f *freeReader) scan(ctx context.Context, r *report) {
	base := os.Getenv("XDG_RUNTIME_DIR")
	if base == "" {
		base = filepath.Join(home, ".cache")
	}
	root := filepath.Join(base, "freehand-live")
	fi, err := os.Lstat(root)
	if os.IsNotExist(err) {
		return
	}
	if err != nil {
		r.problem("FreeHand", "directory", err)
		return
	}
	if !fi.IsDir() || fi.Sys().(*syscall.Stat_t).Mode&07777 != 0700 || int(fi.Sys().(*syscall.Stat_t).Uid) != os.Getuid() {
		r.problem("FreeHand", "directory", os.ErrPermission)
		return
	}
	entries, err := os.ReadDir(root)
	if err != nil {
		r.problem("FreeHand", "list", err)
		return
	}
	var wg sync.WaitGroup
	replies := make([]struct {
		v   *freeRecord
		err error
	}, len(entries))
	for i, e := range entries {
		if filepath.Ext(e.Name()) != ".sock" {
			continue
		}
		wg.Go(func() { replies[i].v, replies[i].err = describe(ctx, filepath.Join(root, e.Name())) })
	}
	wg.Wait()
	records := map[string]*freeRecord{}
	for _, reply := range replies {
		if reply.err != nil {
			r.problem("FreeHand", "info", reply.err)
			continue
		}
		if v := reply.v; v != nil && (records[v.Session] == nil || v.priority > records[v.Session].priority) {
			records[v.Session] = v
		}
	}
	if f.results == nil {
		f.results = resultCache{}
		f.titles = map[string]freeTitle{}
	}
	for id, v := range records {
		s := session{Id: "freehand@wsl/" + id, Agent: "FreeHand", cwd: v.Cwd}
		if err := f.row(&s, v); err != nil {
			r.problem("FreeHand", "session", err)
			s.unavailable()
		}
		r.Sessions = append(r.Sessions, s)
	}
}
