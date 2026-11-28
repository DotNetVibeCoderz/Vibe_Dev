package dotcode

import (
	"bufio"
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
	"time"
)

func TestConnectModeOverWebSocket(t *testing.T) {
	cli := cliPath(t)
	dir := t.TempDir()
	script := filepath.Join(dir, "s.json")
	if err := os.WriteFile(script, []byte(`{"responses":[{"text":"hello over websocket"}]}`), 0o644); err != nil {
		t.Fatal(err)
	}
	args := []string{"serve", "--port", "0", "--token", "s3cret"}
	var cmd *exec.Cmd
	if strings.HasSuffix(cli, ".dll") {
		cmd = exec.Command("dotnet", append([]string{cli}, args...)...)
	} else {
		cmd = exec.Command(cli, args...)
	}
	cmd.Dir = dir
	cmd.Env = append(os.Environ(), "DOTCODE_CONFIG_DIR="+filepath.Join(dir, ".cfg"))
	stderr, _ := cmd.StderrPipe()
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { _ = cmd.Process.Kill(); _ = cmd.Wait() }()
	line, err := bufio.NewReader(stderr).ReadString('\n')
	if err != nil {
		t.Fatal(err)
	}
	m := regexp.MustCompile(`ws://127\.0\.0\.1:(\d+)`).FindStringSubmatch(line)
	if m == nil {
		t.Fatalf("no port in %q", line)
	}
	url := "ws://127.0.0.1:" + m[1]
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()

	if err := NewClient(&ClientOptions{URL: url, Token: "wrong"}).Start(ctx); err == nil {
		t.Fatal("a wrong token must be rejected")
	}
	client := NewClient(&ClientOptions{URL: url, Token: "s3cret", Cwd: dir})
	if err := client.Start(ctx); err != nil {
		t.Fatal(err)
	}
	session, err := client.CreateSession(ctx, &SessionConfig{
		Model:          "mock:scripted",
		Providers:      map[string]ProviderConfig{"mock": {Type: ProviderMock, Script: script}},
		PersistSession: Bool(false),
		DisableMcp:     true,
	})
	if err != nil {
		t.Fatal(err)
	}
	r, err := session.SendAndWait(ctx, MessageOptions{Prompt: "hi"})
	if err != nil {
		t.Fatal(err)
	}
	if r.Result != "hello over websocket" {
		t.Fatalf("got %q", r.Result)
	}
	if err := client.Stop(); err != nil {
		t.Fatal(err)
	}
	if cmd.ProcessState != nil {
		t.Fatal("Stop in connect mode must leave the server running")
	}
}
