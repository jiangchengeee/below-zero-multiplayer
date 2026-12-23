package proto

import "testing"

// TestParseKeepsEmptyArgs 回归测试：空参数不能消失。
//
// 之前用 strings.Fields 会把连续空格折叠，
// 导致"房间名是空字符串"时后面所有参数位置错乱
// （人数上限那个位置拿到的是别的东西 → 服务器报"人数上限不是数字"）。
func TestParseKeepsEmptyArgs(t *testing.T) {
	m, err := Parse("ROOM_CREATE test  4 open 1 ")
	if err != nil {
		t.Fatalf("解析失败: %v", err)
	}
	// 注意 "test" 和 "4" 之间是两个空格 → 中间是一个空参数（房间名）
	if m.Arg(0) != "test" {
		t.Errorf("第1个参数 = %q，想要 test", m.Arg(0))
	}
	if m.Arg(1) != "" {
		t.Errorf("第2个参数（房间名）应该为空，实际是 %q", m.Arg(1))
	}
	if m.Arg(2) != "4" {
		t.Errorf("第3个参数（人数上限）= %q，想要 4", m.Arg(2))
	}
	if m.Arg(3) != "open" {
		t.Errorf("第4个参数 = %q，想要 open", m.Arg(3))
	}
	n, err := m.IntArg(2)
	if err != nil || n != 4 {
		t.Errorf("IntArg(2) = %d, err=%v，想要 4", n, err)
	}
}

// TestParseRoundTrip 编出去再解回来要一样（含空参数）。
func TestParseRoundTrip(t *testing.T) {
	args := []string{"room1", "", "4", "open", "1", ""}
	line := string(Build("ROOM_CREATE", args...))
	m, err := Parse(line)
	if err != nil {
		t.Fatalf("解析失败: %v", err)
	}
	if m.Type != "ROOM_CREATE" {
		t.Errorf("类型 = %q", m.Type)
	}
	for i, want := range args {
		if got := m.Arg(i); got != want {
			t.Errorf("Arg(%d) = %q，想要 %q", i, got, want)
		}
	}
}
