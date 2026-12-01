package media

import (
	"encoding/binary"
	"testing"
)

func TestGuessExtFromBytes(t *testing.T) {
	cases := []struct {
		name string
		data []byte
		want string
	}{
		{"png", []byte{0x89, 'P', 'N', 'G', 0x0d, 0x0a, 0x1a, 0x0a}, ".png"},
		{"jpg", []byte{0xFF, 0xD8, 0xFF, 0xE0}, ".jpg"},
		{"gif", []byte{'G', 'I', 'F', '8', '9', 'a'}, ".gif"},
		{"mp3", []byte{'I', 'D', '3', 0x03}, ".mp3"},
		{"wav", []byte("RIFF\x24\x00\x00\x00WAVEfmt "), ".wav"},
		{"webp", []byte("RIFF\x24\x00\x00\x00WEBPVP8 "), ".webp"},
		{"avi_not_wav", []byte("RIFF\x24\x00\x00\x00AVI LIST"), ".bin"},
		{"short_riff", []byte("RIFF\x00\x00"), ".bin"},
		{"unknown", []byte{1, 2, 3, 4}, ".bin"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := GuessExtFromBytes(tc.data); got != tc.want {
				t.Fatalf("GuessExtFromBytes = %q, want %q", got, tc.want)
			}
		})
	}
}

func TestBuildSampleWAVBounds(t *testing.T) {
	def := BuildSampleWAV(0)
	if len(def) != 44+16000*3*2 {
		t.Fatalf("expected default 3s WAV size 96044, got %d", len(def))
	}
	if string(def[0:4]) != "RIFF" || string(def[8:12]) != "WAVE" {
		t.Fatal("invalid RIFF/WAVE header")
	}

	clamped := BuildSampleWAV(999999)
	expectedMax := 44 + 16000*maxSampleSeconds*2
	if len(clamped) != expectedMax {
		t.Fatalf("expected clamped WAV size %d, got %d", expectedMax, len(clamped))
	}
	riffSize := binary.LittleEndian.Uint32(clamped[4:8])
	dataSize := binary.LittleEndian.Uint32(clamped[40:44])
	if int(riffSize)+8 != len(clamped) || int(dataSize)+44 != len(clamped) {
		t.Fatalf("header size mismatch: len=%d riff=%d data=%d", len(clamped), riffSize, dataSize)
	}
}
