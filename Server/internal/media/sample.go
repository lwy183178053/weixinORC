package media

import (
	"bytes"
	"encoding/binary"
	"image"
	"image/color"
	"image/png"
	"math"
	"strings"
)

const maxSampleSeconds = 60

func GuessExtFromBytes(b []byte) string {
	if len(b) >= 4 {
		if b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' {
			return ".png"
		}
		if b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF {
			return ".jpg"
		}
		if len(b) >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' {
			if b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E' {
				return ".wav"
			}
			if b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' {
				return ".webp"
			}
		}
		if b[0] == 'G' && b[1] == 'I' && b[2] == 'F' {
			return ".gif"
		}
		if b[0] == 'I' && b[1] == 'D' && b[2] == '3' {
			return ".mp3"
		}
	}
	return ".bin"
}

func DetectCategory(ext, mimeType string) string {
	switch strings.ToLower(ext) {
	case ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp":
		return "image"
	case ".wav", ".mp3", ".amr", ".silk", ".ogg", ".m4a":
		return "audio"
	case ".mp4", ".mov", ".avi", ".mkv":
		return "video"
	default:
		if strings.HasPrefix(mimeType, "image/") {
			return "image"
		}
		if strings.HasPrefix(mimeType, "audio/") {
			return "audio"
		}
		if strings.HasPrefix(mimeType, "video/") {
			return "video"
		}
		return "file"
	}
}

func BuildSamplePNG() []byte {
	const w, h = 420, 220
	img := image.NewRGBA(image.Rect(0, 0, w, h))
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			r := uint8(96 + (x*80)/w)
			g := uint8(74 + (y*95)/h)
			b := uint8(230 - (x*45)/w)
			if x < 16 || x >= w-16 || y < 16 || y >= h-16 {
				r, g, b = 248, 250, 252
			}
			dx := float64(x - w/2)
			dy := float64(y - h/2)
			dist := math.Sqrt(dx*dx + dy*dy)
			if dist <= 46 && dist >= 34 {
				r, g, b = 255, 255, 255
			} else if dist < 34 {
				r, g, b = 16, 185, 129
			}
			img.SetRGBA(x, y, color.RGBA{R: r, G: g, B: b, A: 255})
		}
	}
	var buf bytes.Buffer
	_ = png.Encode(&buf, img)
	return buf.Bytes()
}

// BuildSampleWAV builds a pleasant multi-tone chime PCM WAV (16kHz, 16-bit mono) for voice testing.
func BuildSampleWAV(seconds int) []byte {
	if seconds <= 0 {
		seconds = 3
	}
	if seconds > maxSampleSeconds {
		seconds = maxSampleSeconds
	}
	const sampleRate = 16000
	numSamples := sampleRate * seconds
	dataSize := uint32(numSamples * 2)

	out := make([]byte, 44+numSamples*2)
	copy(out[0:4], "RIFF")
	binary.LittleEndian.PutUint32(out[4:8], 36+dataSize)
	copy(out[8:12], "WAVE")
	copy(out[12:16], "fmt ")
	binary.LittleEndian.PutUint32(out[16:20], 16)
	binary.LittleEndian.PutUint16(out[20:22], 1)
	binary.LittleEndian.PutUint16(out[22:24], 1)
	binary.LittleEndian.PutUint32(out[24:28], sampleRate)
	binary.LittleEndian.PutUint32(out[28:32], sampleRate*2)
	binary.LittleEndian.PutUint16(out[32:34], 2)
	binary.LittleEndian.PutUint16(out[34:36], 16)
	copy(out[36:40], "data")
	binary.LittleEndian.PutUint32(out[40:44], dataSize)

	notes := []float64{523.25, 659.25, 783.99, 1046.50}
	for i := 0; i < numSamples; i++ {
		t := float64(i) / sampleRate
		noteIdx := int(t*2) % len(notes)
		localT := math.Mod(t, 0.5)
		env := math.Sin(math.Min(1.0, localT/0.03)*math.Pi/2) * math.Exp(-localT*3.2)
		val := 0.45 * env * math.Sin(2*math.Pi*notes[noteIdx]*t)
		sample := uint16(int16(val * 32767))
		binary.LittleEndian.PutUint16(out[44+i*2:44+i*2+2], sample)
	}
	return out
}
