package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"

	"strings"
	"syscall"
)

func generation(pid int) (string, error) {
	if pid <= 0 {
		return "", errInvalid
	}
	b, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid))
	if err != nil {
		return "", err
	}
	i := bytes.LastIndexByte(b, ')')
	parts := bytes.Fields(b[i+1:])
	if i < 0 || len(parts) < 20 {
		return "", errInvalid
	}
	return string(parts[19]), nil
}
func pane(pid int, start string) (*string, error) {
	b, err := os.ReadFile(fmt.Sprintf("/proc/%d/environ", pid))
	if os.IsNotExist(err) || err == syscall.ESRCH {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	for _, part := range bytes.Split(b, []byte{0}) {
		if val, ok := bytes.CutPrefix(part, []byte("WT_SESSION=")); ok && len(val) > 0 {
			now, err := generation(pid)
			if os.IsNotExist(err) {
				return nil, nil
			}
			if err != nil {
				return nil, err
			}
			if now != start {
				return nil, nil
			}
			id := strings.ToLower(string(val))
			if !uuid.MatchString(id) {
				return nil, errInvalid
			}
			return &id, nil
		}
	}
	return nil, nil
}

type result struct{ state, turn string }

var idle = result{"idle", ""}

type revision struct {
	size, mtime int64
	ino         uint64
}

func rev(fi os.FileInfo) revision {
	return revision{fi.Size(), fi.ModTime().UnixNano(), fi.Sys().(*syscall.Stat_t).Ino}
}

type cachedResult struct {
	rev revision
	result
}
type resultCache map[string]cachedResult

func (c resultCache) read(path string, free bool) (result, error) {
	fi, err := os.Stat(path)
	if os.IsNotExist(err) {
		return idle, nil
	}
	if err != nil {
		return result{}, err
	}
	key := rev(fi)
	if v, ok := c[path]; ok && v.rev == key {
		return v.result, nil
	}
	v, err := lastResult(path, free, key.size)
	if err == nil {
		if len(c) >= 64 {
			clear(c)
		}
		c[path] = cachedResult{key, v}
	}
	return v, err
}

// Walk complete JSONL records backwards. A partial last record may span many blocks.
func lastResult(path string, free bool, end int64) (_ result, retErr error) {
	f, err := os.Open(path)
	if err != nil {
		return result{}, err
	}
	defer func() {
		if e := f.Close(); e != nil {
			retErr = errors.Join(retErr, e)
		}
	}()
	var tail []byte
	skip := true
	for end > 0 {
		start := max(0, end-16384)
		b := make([]byte, end-start)
		if _, err = f.ReadAt(b, start); err != nil {
			return result{}, err
		}
		end = start
		for {
			i := bytes.LastIndexByte(b, '\n')
			if i < 0 && start != 0 {
				if !skip {
					tail = append(b, tail...)
				}
				break
			}
			if !skip {
				line := append(b[i+1:len(b):len(b)], tail...)
				if len(line) > 0 {
					v, err := eventResult(line, free)
					if err != nil || v.state != "" {
						return v, err
					}
				}
			}
			skip = false
			tail = nil
			if i < 0 {
				break
			}
			b = b[:i]
		}
	}
	return idle, nil
}
func eventResult(line []byte, free bool) (result, error) {
	if free {
		var e struct {
			Kind, Tool, Status string
			Ts                 any
		}
		dec := json.NewDecoder(bytes.NewReader(line))
		dec.UseNumber()
		if err := dec.Decode(&e); err != nil {
			return result{}, err
		}
		if err := dec.Decode(new(any)); err != io.EOF {
			return result{}, errInvalid
		}
		var state string
		switch {
		case e.Kind == "":
			return result{}, errInvalid
		case e.Kind == "tool_call" && e.Tool == "request_user_input":
			state = "question"
		case e.Kind == "user" || e.Kind == "tool_call" || e.Kind == "tool_result" && e.Tool == "request_user_input":
			return idle, nil
		case e.Kind == "interrupt":
			state = "stopped"
		case e.Kind == "turn_end" && e.Status == "":
			return result{}, errInvalid
		case e.Kind == "turn_end" && e.Status == "error":
			state = "error"
		case e.Kind == "assistant":
			state = "done"
		default:
			return result{}, nil
		}
		if e.Ts == nil {
			return result{}, errInvalid
		}
		return result{state, fmt.Sprint(e.Ts)}, nil
	}
	var e struct {
		Type, UUID, ApiError string
		IsApiErrorMessage    bool
		Message              json.RawMessage
	}
	if err := json.Unmarshal(line, &e); err != nil {
		return result{}, err
	}
	switch e.Type {
	case "":
		return result{}, errInvalid
	case "user":
		return idle, nil
	case "assistant":
		if e.IsApiErrorMessage {
			if e.UUID == "" {
				return result{}, errInvalid
			}
			if e.ApiError == "usage_limit_reached" {
				return result{"limit", e.UUID}, nil
			}
			return result{"error", e.UUID}, nil
		}
		var msg struct {
			Stop string `json:"stop_reason"`
		}
		if err := json.Unmarshal(e.Message, &msg); err != nil {
			return result{}, err
		}
		if msg.Stop == "end_turn" {
			if e.UUID == "" {
				return result{}, errInvalid
			}
			return result{"done", e.UUID}, nil
		}
		return idle, nil
	}
	return result{}, nil
}
