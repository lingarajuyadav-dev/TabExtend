#pragma once
#include <array>
#include <cstdint>
#include <cstring>

namespace TabExtend::Idd
{
    // Generates a valid 128-byte VESA EDID 1.4 block for a 12.4" 16:10 display (Galaxy Tab S7+).
    inline std::array<uint8_t, 128> BuildEdid(uint32_t width, uint32_t height, uint32_t refreshHz)
    {
        std::array<uint8_t, 128> edid{};

        // 0..7: Fixed header
        const uint8_t header[8] = { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 };
        std::memcpy(edid.data(), header, 8);

        // 8..9: Manufacturer ID "TXD" (T=20, X=24, D=4 -> big-endian compressed ASCII)
        uint16_t mfg = static_cast<uint16_t>(((20 & 0x1F) << 10) | ((24 & 0x1F) << 5) | (4 & 0x1F));
        edid[8] = static_cast<uint8_t>(mfg >> 8);
        edid[9] = static_cast<uint8_t>(mfg & 0xFF);

        // 10..11: Product code (0x07S7 -> 0x0757 LE)
        edid[10] = 0x57;
        edid[11] = 0x07;

        // 12..15: Serial number
        edid[12] = 0x01;
        edid[13] = 0x00;
        edid[14] = 0x00;
        edid[15] = 0x00;

        // 16..17: Manufacture week & year (2026)
        edid[16] = 10;
        edid[17] = 36; // 1990 + 36 = 2026

        // 18..19: EDID 1.4
        edid[18] = 1;
        edid[19] = 4;

        // 20..24: Digital input (DisplayPort / 8bpc), 27cm x 17cm (12.4" 16:10), gamma 2.2
        edid[20] = 0xA5;
        edid[21] = 27; // cm horizontal
        edid[22] = 17; // cm vertical
        edid[23] = 120; // gamma 2.20
        edid[24] = 0x06; // RGB 4:4:4, preferred timing mode includes native pixel format

        // 25..34: sRGB chromaticity coordinates
        const uint8_t chroma[10] = { 0xEE, 0x91, 0xA3, 0x54, 0x4C, 0x99, 0x26, 0x0F, 0x50, 0x54 };
        std::memcpy(&edid[25], chroma, 10);

        // 35..37: Established timings (none required)
        // 38..53: Standard timings unused (0x01, 0x01)
        for (int i = 38; i < 54; i += 2)
        {
            edid[i] = 0x01;
            edid[i + 1] = 0x01;
        }

        // 54..71: Descriptor 1 - Detailed Timing Descriptor for (width x height @ refreshHz)
        const uint32_t hBlank = 160;
        const uint32_t vBlank = 48;
        const uint32_t hTotal = width + hBlank;
        const uint32_t vTotal = height + vBlank;
        const uint32_t pixelClock10KHz = (hTotal * vTotal * refreshHz) / 10000;

        uint8_t* dtd = &edid[54];
        dtd[0] = static_cast<uint8_t>(pixelClock10KHz & 0xFF);
        dtd[1] = static_cast<uint8_t>((pixelClock10KHz >> 8) & 0xFF);
        dtd[2] = static_cast<uint8_t>(width & 0xFF);
        dtd[3] = static_cast<uint8_t>(hBlank & 0xFF);
        dtd[4] = static_cast<uint8_t>(((width >> 8) << 4) | ((hBlank >> 8) & 0x0F));
        dtd[5] = static_cast<uint8_t>(height & 0xFF);
        dtd[6] = static_cast<uint8_t>(vBlank & 0xFF);
        dtd[7] = static_cast<uint8_t>(((height >> 8) << 4) | ((vBlank >> 8) & 0x0F));
        dtd[8] = 48;  // H sync offset
        dtd[9] = 32;  // H sync width
        dtd[10] = (3 << 4) | 6; // V sync offset=3, width=6
        dtd[11] = 0;
        dtd[12] = 0x0B; // 267 mm low byte
        dtd[13] = 0xA7; // 167 mm low byte
        dtd[14] = 0x10; // 267/167 high nibbles (0x10B x 0x0A7)
        dtd[15] = 0;
        dtd[16] = 0;
        dtd[17] = 0x1E; // Non-interlaced, digital separate sync

        // 72..89: Descriptor 2 - Monitor Name ("TabExtend S7+")
        uint8_t* nameDesc = &edid[72];
        nameDesc[3] = 0xFC;
        const char name[13] = { 'T','a','b','E','x','t','e','n','d',' ','S','7','+' };
        std::memcpy(&nameDesc[5], name, 13);

        // 90..107: Descriptor 3 - Monitor Range Limits (24-75 Hz)
        uint8_t* rangeDesc = &edid[90];
        rangeDesc[3] = 0xFD;
        rangeDesc[5] = 24;   // min V Hz
        rangeDesc[6] = 75;   // max V Hz
        rangeDesc[7] = 20;   // min H kHz
        rangeDesc[8] = 160;  // max H kHz
        rangeDesc[9] = 40;   // max pixel clock (400 MHz)

        // 108..125: Descriptor 4 - Dummy descriptor
        edid[108 + 3] = 0x10;

        // 126: Extension flag = 0
        edid[126] = 0;

        // 127: Checksum so sum of all 128 bytes == 0 (mod 256)
        uint32_t sum = 0;
        for (int i = 0; i < 127; ++i) sum += edid[i];
        edid[127] = static_cast<uint8_t>((256 - (sum & 0xFF)) & 0xFF);
        return edid;
    }
}
