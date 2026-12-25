package transport

import (
	"bufio"
	"bytes"
	"errors"
)

// MaxMessageBytes is the maximum complete client message payload, excluding
// the trailing newline. It leaves room for encoded 256 KiB restores while
// preventing a single malformed frame from allocating unbounded memory.
const MaxMessageBytes = 512 * 1024

var ErrMessageTooLarge = errors.New("protocol message exceeds maximum frame size")

func readBoundedLine(reader *bufio.Reader) ([]byte, error) {
	line := make([]byte, 0, 4096)
	for {
		fragment, err := reader.ReadSlice('\n')
		if len(fragment) > 0 {
			payloadBytes := len(fragment)
			if fragment[len(fragment)-1] == '\n' {
				payloadBytes--
				if payloadBytes > 0 && fragment[payloadBytes-1] == '\r' {
					payloadBytes--
				}
			}
			if len(line)+payloadBytes > MaxMessageBytes {
				return nil, ErrMessageTooLarge
			}
			line = append(line, fragment...)
		}
		if err == nil {
			return bytes.TrimRight(line, "\r\n"), nil
		}
		if !errors.Is(err, bufio.ErrBufferFull) {
			return nil, err
		}
	}
}
