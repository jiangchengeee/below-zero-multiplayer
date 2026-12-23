// Package proto 定义 BZM 的线上协议。
//
// 协议只是一份"语言无关的约定"：客户端（C#）和服务器（Go）各自实现一遍，
// 两边看到的是同一串字节。以后换成二进制格式、换成 UDP 通道，
// 改的也只会是这个包，不会污染别处。
//
// M2 阶段协议还是最简单的"文本行"，一条消息一行：
//
//	POS <玩家id> <x> <y> <z>
//
// 例如：
//
//	POS 1 -176.9 -5.9 -489.1
//
// 注意：这里的"一条消息"**不含**结尾的换行符。
// 换行只是 TCP 上用来分帧的分隔符，属于传输层的活（见 internal/transport）。
// 将来换成 UDP，一个数据报就是一条消息，根本没有换行这回事。
package proto

import (
	"fmt"
	"strconv"
	"strings"
)

// 消息类型常量定义在 message.go。
// 这里只剩下 Pos 这个"位置消息"的结构体和它的解析（历史遗留的专用解析路径）。

// Pos 是一条位置消息。
type Pos struct {
	PlayerID int
	X, Y, Z  float64
}

// Marshal 把 Pos 编码成一条消息（**不含**结尾换行——那归传输层管）。
// 注意保留 1 位小数，和 C# 客户端的 {x:F1} 保持一致。
func (p Pos) Marshal() []byte {
	return []byte(fmt.Sprintf("%s %d %.1f %.1f %.1f",
		TypePos, p.PlayerID, p.X, p.Y, p.Z))
}

// ParsePos 解析一行（不含结尾换行）成 Pos。
//
// 这里做校验只是为了"看得懂的在日志里记一下、看不懂的丢掉"。
// 现阶段服务器不重新编码，直接把原始字节转发出去——
// 少一次解析/编码，也少一处两边不一致的可能。
func ParsePos(line string) (Pos, error) {
	fields := strings.Fields(line)
	if len(fields) != 5 {
		return Pos{}, fmt.Errorf("字段数不对（要 5 个，实际 %d 个）: %q", len(fields), line)
	}
	if fields[0] != TypePos {
		return Pos{}, fmt.Errorf("未知消息类型 %q", fields[0])
	}

	id, err := strconv.Atoi(fields[1])
	if err != nil {
		return Pos{}, fmt.Errorf("玩家 id 不是整数: %q", fields[1])
	}

	var v [3]float64
	for i := 0; i < 3; i++ {
		v[i], err = strconv.ParseFloat(fields[2+i], 64)
		if err != nil {
			return Pos{}, fmt.Errorf("坐标不是数字: %q", fields[2+i])
		}
	}

	return Pos{PlayerID: id, X: v[0], Y: v[1], Z: v[2]}, nil
}
