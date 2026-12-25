#pragma once
#define WIDTH 3365
#define HEIGHT 1318
#define BAND 173
#define FRAMES 64
#define BAND_X(frame) (((frame) * 79) % (WIDTH - BAND))
#define BACKGROUND(frame) (0xff000000u | (frame) | (0x71u << 8) | (0xc3u << 16))
#define FOREGROUND(frame) (0xff000000u | 0xe1u | ((frame) << 8) | (0x29u << 16))
