package transport

import (
	"bufio"
	"bytes"
	"errors"
	"io"
	"net"
	"strings"
	"testing"
)

func TestReadBoundedLineAcceptsMaximumPayload(t *testing.T) {
	payload := strings.Repeat("x", MaxMessageBytes)
	line, err := readBoundedLine(bufio.NewReader(
		strings.NewReader(payload + "\r\n")))
	if err != nil {
		t.Fatal(err)
	}
	if len(line) != MaxMessageBytes || line[len(line)-1] != 'x' {
		t.Fatalf("line length = %d", len(line))
	}
}

func TestReadBoundedLineRejectsOversizedPayloadBeforeDispatch(t *testing.T) {
	input := strings.NewReader(strings.Repeat("x", MaxMessageBytes+1) + "\n")
	_, err := readBoundedLine(bufio.NewReaderSize(input, 2048))
	if !errors.Is(err, ErrMessageTooLarge) {
		t.Fatalf("oversized error = %v", err)
	}
}

func TestTCPConnectionRejectsOversizedFrame(t *testing.T) {
	server, client := net.Pipe()
	defer server.Close()
	defer client.Close()
	go func() {
		_, _ = io.Copy(client, bytes.NewReader(
			append(bytes.Repeat([]byte{'x'}, MaxMessageBytes+1), '\n')))
		_ = client.Close()
	}()
	connection := newTCPConn(server)
	if _, err := connection.ReadMessage(); !errors.Is(err, ErrMessageTooLarge) {
		t.Fatalf("TCP oversized error = %v", err)
	}
}
