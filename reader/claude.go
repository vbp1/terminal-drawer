package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"time"
)

type claudeRecord struct {
	PID                                int
	ProcStart                          json.RawMessage
	SessionID, Entrypoint, Cwd, Status string
	MessagingSocketPath                *string
}
type recordCache struct {
	rev   revision
	value claudeRecord
}
type claudeReader struct {
	records map[string]recordCache
	pending map[string]time.Time
	starts  map[startKey]string
	stamp   revision
	titles  map[string]*title
	results resultCache
}
type startKey struct {
	sid string
	pid int
}

var errPendingStart = errors.New("нет пути к сессии в журнале запуска")

func (c *claudeReader) transcript(sid string, pid int) (_ string, retErr error) {
	journal := filepath.Join(home, ".claude/state/session-journal/events.jsonl")
	fi, err := os.Stat(journal)
	if os.IsNotExist(err) {
		return "", errPendingStart
	}
	if err != nil {
		return "", err
	}
	if stamp := rev(fi); stamp != c.stamp {
		f, err := os.Open(journal)
		if err != nil {
			return "", err
		}
		defer func() {
			if e := f.Close(); e != nil {
				retErr = errors.Join(retErr, e)
			}
		}()
		entries := map[startKey]string{}
		dec := json.NewDecoder(f)
		for {
			var e struct {
				Ev      string
				Session string `json:"session_id"`
				Pid     int
				Path    string `json:"transcript_path"`
			}
			err = dec.Decode(&e)
			if err == io.EOF {
				break
			}
			if err != nil {
				return "", err
			}
			if e.Ev == "" {
				return "", errInvalid
			}
			if e.Ev == "start" {
				entries[startKey{e.Session, e.Pid}] = e.Path
			}
		}
		c.starts = entries
		c.stamp = stamp
	}
	path := c.starts[startKey{sid, pid}]
	if path == "" {
		return "", errPendingStart
	}
	if filepath.Base(path) != sid+".jsonl" || filepath.Dir(filepath.Dir(filepath.Clean(path))) != filepath.Join(home, ".claude/projects") {
		return "", errInvalid
	}
	resolved, err := filepath.EvalSymlinks(path)
	if os.IsNotExist(err) {
		return "", nil
	}
	if err != nil {
		return "", err
	}
	if filepath.Dir(filepath.Dir(resolved)) != filepath.Join(home, ".claude/projects") || filepath.Base(resolved) != sid+".jsonl" {
		return "", errInvalid
	}
	return resolved, nil
}

type title struct {
	offset     int64
	stamp      revision
	custom, ai string
}

func (t *title) update(path, sid string) (_ string, retErr error) {
	f, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer func() {
		if e := f.Close(); e != nil {
			retErr = errors.Join(retErr, e)
		}
	}()
	fi, err := f.Stat()
	if err != nil {
		return "", err
	}
	stamp := rev(fi)
	if stamp.ino != t.stamp.ino || stamp.size < t.offset || stamp.size == t.stamp.size && stamp.mtime != t.stamp.mtime {
		*t = title{}
	}
	t.stamp = stamp
	if stamp.size > t.offset {
		if _, err = f.Seek(t.offset, io.SeekStart); err != nil {
			return "", err
		}
		reader := bufio.NewReader(f)
		for {
			line, err := reader.ReadBytes('\n')
			if err == io.EOF {
				break
			}
			if err != nil {
				return "", err
			}
			if bytes.Contains(line, []byte(`"ai-title"`)) || bytes.Contains(line, []byte(`"custom-title"`)) {
				var e struct {
					SessionID, Type      string
					AiTitle, CustomTitle *string
				}
				if err = json.Unmarshal(line, &e); err != nil {
					return "", err
				}
				if e.SessionID == sid {
					switch e.Type {
					case "custom-title":
						if e.CustomTitle == nil {
							return "", errInvalid
						}
						t.custom = *e.CustomTitle
					case "ai-title":
						if e.AiTitle == nil {
							return "", errInvalid
						}
						t.ai = *e.AiTitle
					}
				}
			}
			t.offset += int64(len(line))
		}
	}
	if t.custom != "" {
		return t.custom, nil
	}
	return t.ai, nil
}
func (c *claudeReader) row(s *session, v claudeRecord, t *title) error {
	path, err := c.transcript(v.SessionID, v.PID)
	if err != nil {
		return err
	}
	name := ""
	if path != "" {
		name, err = t.update(path, v.SessionID)
		if err != nil {
			return err
		}
	}
	if name == "" {
		name = "Claude Code"
	}
	s.Titles = []string{name}
	for _, ch := range "✳⠂⠐◐◓◑◒" {
		s.Titles = append(s.Titles, string(ch)+" "+name)
	}
	switch v.Status {
	case "waiting":
		s.State = "question"
	case "busy", "shell":
		s.State = "work"
	case "idle":
		s.State = "idle"
		if path != "" {
			res, err := c.results.read(path, false)
			if err != nil {
				return err
			}
			s.State = res.state
			s.Turn = res.turn
		}
	default:
		return errInvalid
	}
	return nil
}
func (c *claudeReader) scan(ctx context.Context, r *report) {
	dir := filepath.Join(home, ".claude/sessions")
	entries, err := os.ReadDir(dir)
	if os.IsNotExist(err) {
		return
	}
	if err != nil {
		r.problem("Claude", "directory", err)
		return
	}
	records := map[string]recordCache{}
	titles := map[string]*title{}
	waiting := map[string]time.Time{}
	if c.results == nil {
		c.results = resultCache{}
	}
	for _, e := range entries {
		if ctx.Err() != nil {
			return
		}
		if filepath.Ext(e.Name()) != ".json" {
			continue
		}
		path := filepath.Join(dir, e.Name())
		fi, err := os.Stat(path)
		if err != nil {
			r.problem("Claude", "stat", err)
			continue
		}
		rec := c.records[path]
		if stamp := rev(fi); rec.rev != stamp {
			b, err := os.ReadFile(path)
			rec = recordCache{rev: stamp}
			if err == nil {
				err = json.Unmarshal(b, &rec.value)
			}
			if err != nil {
				r.problem("Claude", "registration", err)
				continue
			}
		}
		records[path] = rec
		v := rec.value
		if v.Entrypoint == "sdk-cli" {
			continue
		}
		start, err := generation(v.PID)
		if os.IsNotExist(err) {
			continue
		}
		if err != nil {
			r.problem("Claude", "process", err)
			continue
		}
		if string(v.ProcStart) != start && string(v.ProcStart) != strconv.Quote(start) {
			continue
		}
		if !uuid.MatchString(v.SessionID) || v.MessagingSocketPath == nil || v.Cwd == "" {
			r.problem("Claude", "live registration", errInvalid)
			continue
		}
		s := session{Id: "claude@wsl/" + v.SessionID, Agent: "Claude", cwd: v.Cwd}
		t := c.titles[s.Id]
		if t == nil {
			t = &title{}
		}
		titles[s.Id] = t
		s.Pane, err = pane(v.PID, start)
		if err == nil {
			err = c.row(&s, v, t)
		}
		if err != nil {
			s.unavailable()
			if errors.Is(err, errPendingStart) {
				since := c.pending[s.Id]
				if since.IsZero() {
					since = time.Now()
				}
				waiting[s.Id] = since
				if time.Since(since) < 5*time.Second {
					s.State = "starting"
				} else {
					r.Issues = append(r.Issues, "Claude: Claude Code: "+errPendingStart.Error())
				}
			} else {
				r.problem("Claude", "session", err)
			}
		}
		r.Sessions = append(r.Sessions, s)
	}
	c.records = records
	c.pending = waiting
	c.titles = titles
}
