package proto

import "testing"

// TestParsePos 用一组固定的"测试向量"验证协议解析。
//
// 这些向量以后要跟 C# 客户端那份用同一组——两边都从这里挑同样的输入，
// 一旦哪一边改坏了，测试立刻红。这就是"跨语言协议"最便宜的防错手段。
func TestParsePos(t *testing.T) {
	ok := []struct {
		line string
		want Pos
	}{
		{"POS 1 -176.9 -5.9 -489.1", Pos{PlayerID: 1, X: -176.9, Y: -5.9, Z: -489.1}},
		{"POS 2 0.0 0.0 0.0", Pos{PlayerID: 2, X: 0, Y: 0, Z: 0}},
		{"POS 3 100.5 -200.25 300.125", Pos{PlayerID: 3, X: 100.5, Y: -200.25, Z: 300.125}},
		{"  POS   7   1.5   2.5   3.5  ", Pos{PlayerID: 7, X: 1.5, Y: 2.5, Z: 3.5}}, // 多余空格也要能认
	}
	for _, c := range ok {
		got, err := ParsePos(c.line)
		if err != nil {
			t.Errorf("ParsePos(%q) 报错了: %v", c.line, err)
			continue
		}
		if got != c.want {
			t.Errorf("ParsePos(%q) = %+v, 想要 %+v", c.line, got, c.want)
		}
	}

	bad := []string{
		"",              // 空行
		"POS 1 2 3",     // 字段不够
		"POS 1 2 3 4 5", // 字段太多
		"HELLO 1 2 3 4", // 未知类型
		"POS abc 1 2 3", // id 不是整数
		"POS 1 abc 2 3", // 坐标不是数字
	}
	for _, line := range bad {
		if _, err := ParsePos(line); err == nil {
			t.Errorf("ParsePos(%q) 应该报错，但它没报", line)
		}
	}
}

// TestPosMarshal 保证我们编出来的东西和 C# 客户端编的一模一样。
// 注意：消息本身不含结尾换行（分帧是传输层的事）。
func TestPosMarshal(t *testing.T) {
	got := string(Pos{PlayerID: 1, X: -176.9, Y: -5.9, Z: -489.1}.Marshal())
	want := "POS 1 -176.9 -5.9 -489.1"
	if got != want {
		t.Errorf("Marshal() = %q, 想要 %q", got, want)
	}
}

// TestParsePosTolerant 确认解析对多余空白/Tab 也宽容（客户端实现细节可能不同）。
func TestParsePosTolerant(t *testing.T) {
	got, err := ParsePos("POS\t1\t-176.9\t-5.9\t-489.1\r")
	if err != nil {
		t.Fatalf("应该能解析: %v", err)
	}
	want := Pos{PlayerID: 1, X: -176.9, Y: -5.9, Z: -489.1}
	if got != want {
		t.Errorf("得到 %+v, 想要 %+v", got, want)
	}
}
