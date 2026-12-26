package server

import (
	"bytes"
	"encoding/base64"
	"image"
	"image/color"
	"image/jpeg"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func TestWorldImportMetaAndIconPreview(t *testing.T) {
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := worldmanager.New(store)
	srv := New(false)
	srv.SetWorldManager(manager)
	creatorID, _ := identity.SteamID64("76561199684221111")
	viewerID, _ := identity.SteamID64("76561199684221112")
	creator := &hub.Client{
		PlayerID: 1, Name: "fophbigi", PersistentID: string(creatorID),
		Send: make(chan []byte, 16),
	}
	viewer := &hub.Client{
		PlayerID: 2, Name: "viewer", PersistentID: string(viewerID),
		Send: make(chan []byte, 16),
	}
	srv.clients[1] = creator
	srv.clients[2] = viewer
	record, err := manager.Create(creatorID, "UP2S", 4)
	if err != nil {
		t.Fatal(err)
	}

	img := image.NewRGBA(image.Rect(0, 0, 8, 8))
	img.Set(0, 0, color.RGBA{R: 20, G: 120, B: 200, A: 255})
	var encoded bytes.Buffer
	if err := jpeg.Encode(&encoded, img, &jpeg.Options{Quality: 80}); err != nil {
		t.Fatal(err)
	}
	icon := base64.StdEncoding.EncodeToString(encoded.Bytes())
	srv.handleWorldImportMeta(creator, proto.Message{Args: []string{
		record.ID, "生存  ·  17 小时 26 分钟  ·  Test", "SavedSeatruck,SavedSnowfox",
		icon, "fophbigi",
	}})

	srv.handleWorldImportMeta(viewer, proto.Message{Args: []string{
		record.ID, "forged", "", "", "viewer",
	}})
	assertNextMessage(t, viewer, "WORLD_ERROR import not_creator")

	if _, err := manager.ImportBase(creatorID, record.ID,
		bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	srv.handleWorldList(creator, proto.Message{Args: []string{""}})
	item, err := proto.Parse(string(<-creator.Send))
	if err != nil {
		t.Fatal(err)
	}
	if len(item.Args) != 20 || item.Arg(16) != "生存  ·  17 小时 26 分钟  ·  Test" ||
		item.Arg(17) != "SavedSeatruck,SavedSnowfox" || item.Arg(18) != "1" ||
		item.Arg(19) != "fophbigi" {
		t.Fatalf("detail metadata item = %#v", item)
	}
	assertNextMessage(t, creator, "WORLD_LIST_END")

	srv.handleWorldIconRequest(viewer, proto.Message{Args: []string{record.ID}})
	iconMessage, err := proto.Parse(string(<-viewer.Send))
	if err != nil {
		t.Fatal(err)
	}
	if len(iconMessage.Args) != 2 || iconMessage.Type != proto.TypeWorldIcon ||
		iconMessage.Arg(0) != record.ID || iconMessage.Arg(1) != icon {
		t.Fatalf("icon response mismatch: %#v", iconMessage)
	}
}
