// Terminal Drawer WSL reader. Only export the metadata required by the drawer.
package main

import (
	"bytes"
	"cmp"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"slices"
	"strings"
	"sync"
	"time"
)

var home string
var uuid = regexp.MustCompile("^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$")
var errInvalid = errors.New("invalid session metadata")

type session struct {
	Id, Agent, State, Turn string
	Titles                 []string
	Pane                   *string
	Thread                 string `json:",omitempty"`
	Topic                  string `json:",omitempty"`
	Project                *string
	cwd                    string
}
type report struct {
	Sessions []session
	Issues   []string
}

// Do not log RPC, terminal, path or transcript contents.
func (r *report) problem(agent, operation string, err error) {
	r.Issues = append(r.Issues, fmt.Sprintf("%s: %s (%T)", agent, operation, err))
}
func (s *session) unavailable() {
	s.State = "unavailable"
	s.Turn = ""
	s.Titles = []string{}
	s.cwd = ""
	s.Topic = ""
}
func project(parent context.Context, cwd string) (*string, error) {
	if !filepath.IsAbs(cwd) {
		return nil, errInvalid
	}
	ctx, cancel := context.WithTimeout(parent, 2*time.Second)
	defer cancel()
	c := exec.CommandContext(ctx, "git", "-C", cwd, "worktree", "list", "--porcelain")
	for _, v := range os.Environ() {
		if !strings.HasPrefix(v, "GIT_") && !strings.HasPrefix(v, "LC_ALL=") {
			c.Env = append(c.Env, v)
		}
	}
	c.Env = append(c.Env, "LC_ALL=C")
	out, err := c.Output()
	if err != nil {
		var e *exec.ExitError
		if errors.As(err, &e) && e.ExitCode() == 128 && bytes.HasPrefix(e.Stderr, []byte("fatal: not a git repository (or any of the parent directories): .git")) {
			return nil, nil
		}
		return nil, err
	}
	first, _, _ := strings.Cut(string(out), "\n")
	path, ok := strings.CutPrefix(first, "worktree ")
	if !ok || path == "" {
		return nil, errInvalid
	}
	name := filepath.Base(path)
	return &name, nil
}

type projectInfo struct {
	name  *string
	until time.Time
}
type reader struct {
	codex    codexClient
	claude   claudeReader
	free     freeReader
	projects map[string]projectInfo
}

func (d *reader) snapshot(ctx context.Context) report {
	var parts [3]report
	var wg sync.WaitGroup
	for i, scan := range []func(context.Context, *report){d.codex.scan, d.claude.scan, d.free.scan} {
		wg.Go(func() {
			sub, cancel := context.WithTimeout(ctx, 5*time.Second)
			defer cancel()
			scan(sub, &parts[i])
			if sub.Err() != nil {
				parts[i] = report{}
				parts[i].problem([]string{"Codex", "Claude", "FreeHand"}[i], "scan", sub.Err())
			}
		})
	}
	wg.Wait()
	r := report{[]session{}, []string{}}
	for _, p := range parts {
		r.Sessions = append(r.Sessions, p.Sessions...)
		r.Issues = append(r.Issues, p.Issues...)
	}
	next := map[string]projectInfo{}
	now := time.Now()
	var mu sync.Mutex
	dirs := map[string]bool{}
	for _, s := range r.Sessions {
		if s.cwd != "" {
			dirs[s.cwd] = true
		}
	}
	for dir := range dirs {
		wg.Go(func() {
			p := d.projects[dir]
			var err error
			if !now.Before(p.until) {
				p.name, err = project(ctx, dir)
				p.until = now.Add(30 * time.Second)
			}
			mu.Lock()
			defer mu.Unlock()
			if err != nil {
				r.problem("Git", "worktree", err)
				return
			}
			next[dir] = p
		})
	}
	wg.Wait()
	d.projects = next
	for i, s := range r.Sessions {
		r.Sessions[i].Project = next[s.cwd].name
	}
	slices.SortFunc(r.Sessions, func(a, b session) int { return cmp.Compare(a.Id, b.Id) })
	slices.Sort(r.Issues)
	r.Issues = slices.Compact(r.Issues)
	return r
}
func run() (err error) {
	home, err = os.UserHomeDir()
	if err != nil {
		return err
	}
	var d reader
	defer func() { err = errors.Join(err, d.codex.disconnect()) }()
	out := json.NewEncoder(os.Stdout)
	for {
		ctx, cancel := context.WithTimeout(context.Background(), 9*time.Second)
		r := d.snapshot(ctx)
		err = ctx.Err()
		cancel()
		if err != nil {
			return err
		}
		if err = out.Encode(r); err != nil {
			return err
		}
		time.Sleep(time.Second)
	}
}
func main() {
	// Avoid waking a large worker pool for the once-per-second scan.
	runtime.GOMAXPROCS(min(2, runtime.GOMAXPROCS(0)))
	if err := run(); err != nil {
		fmt.Fprintf(os.Stderr, "WSL reader: %T\n", err)
		os.Exit(1)
	}
}
