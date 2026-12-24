/*
 * A minimal 64-bit Photoshop filter (8BF) for the filter host tests: it inverts the color
 * planes of the whole image and never shows a dialog. Only the FilterRecord fields it reads
 * are declared; their layout follows the Photoshop filter interface as PSFilterHost marshals
 * it (sequential, 4-byte packing). Build with build.cmd from a VS x64 tools prompt.
 */
#include <stdint.h>

#pragma pack(push, 4)
typedef struct { short v, h; } Point16;
typedef struct { short top, left, bottom, right; } Rect16;
typedef struct { unsigned short red, green, blue; } RGBColor;

typedef struct {
    int32_t serial;
    void *abortProc;
    void *progressProc;
    void *parameters;
    Point16 imageSize;
    short planes;
    Rect16 filterRect;
    RGBColor background;
    RGBColor foreground;
    int32_t maxSpace;
    int32_t bufferSpace;
    Rect16 inRect;
    short inLoPlane;
    short inHiPlane;
    Rect16 outRect;
    short outLoPlane;
    short outHiPlane;
    uint8_t *inData;
    int32_t inRowBytes;
    uint8_t *outData;
    int32_t outRowBytes;
} FilterRecordHead;
#pragma pack(pop)

enum { SelectorAbout, SelectorParameters, SelectorPrepare, SelectorStart, SelectorContinue, SelectorFinish };

static short ColorPlanes(const FilterRecordHead *record)
{
    /* Leave a fourth (alpha) plane alone. */
    return record->planes > 3 ? 3 : record->planes;
}

__declspec(dllexport) void PluginMain(short selector, FilterRecordHead *record, intptr_t *data, short *result)
{
    (void)data;
    *result = 0;
    switch (selector)
    {
    case SelectorPrepare:
        record->bufferSpace = 0;
        break;
    case SelectorStart:
        record->inRect = record->filterRect;
        record->outRect = record->filterRect;
        record->inLoPlane = record->outLoPlane = 0;
        record->inHiPlane = record->outHiPlane = (short)(ColorPlanes(record) - 1);
        break;
    case SelectorContinue:
    {
        const int width = record->outRect.right - record->outRect.left;
        const int height = record->outRect.bottom - record->outRect.top;
        const int planes = record->outHiPlane - record->outLoPlane + 1;
        for (int y = 0; y < height; y++)
        {
            const uint8_t *in = record->inData + (intptr_t)y * record->inRowBytes;
            uint8_t *out = record->outData + (intptr_t)y * record->outRowBytes;
            for (int x = 0; x < width * planes; x++)
                out[x] = (uint8_t)(255 - in[x]);
        }
        Rect16 empty = { 0, 0, 0, 0 };
        record->inRect = empty;
        record->outRect = empty;
        break;
    }
    default:
        break;
    }
}
