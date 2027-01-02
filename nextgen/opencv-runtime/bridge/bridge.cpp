// EasyCon OpenCV ABI-v1 bridge (matches nextgen/opencv-runtime/src/lib.rs).
// Build against a trusted native OpenCV >= 5 SDK; see serve-parity-gap.md.
#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>
#include <cstdint>
#include <cstring>

extern "C" {

struct RawImage {
    const uint8_t* pixels;
    size_t length;
    uint32_t width;
    uint32_t height;
};

struct Match {
    int32_t x;
    int32_t y;
    double score;
};

struct Version {
    uint32_t major;
    uint32_t minor;
    uint32_t revision;
    uint32_t compiled_major;
};

uint32_t easycon_opencv_abi() { return 1; }

Version easycon_opencv_version() {
    Version v;
    v.major = CV_VERSION_MAJOR;
    v.minor = CV_VERSION_MINOR;
    v.revision = CV_VERSION_REVISION;
    v.compiled_major = CV_VERSION_MAJOR;
    return v;
}

int32_t easycon_opencv_match(const RawImage* source, const RawImage* templ,
                             uint32_t method, Match* out, char* err, size_t err_len) {
    try {
        cv::Mat src(static_cast<int>(source->height), static_cast<int>(source->width),
                    CV_8UC3, const_cast<uint8_t*>(source->pixels));
        cv::Mat tmpl(static_cast<int>(templ->height), static_cast<int>(templ->width),
                     CV_8UC3, const_cast<uint8_t*>(templ->pixels));
        cv::Mat result;
        cv::matchTemplate(src, tmpl, result, static_cast<int>(method));
        double min_val = 0, max_val = 0;
        cv::Point min_loc, max_loc;
        cv::minMaxLoc(result, &min_val, &max_val, &min_loc, &max_loc);
        // SqDiff / SqDiffNormed: lower is better; the other modes: higher is better.
        const bool use_min = (method == 0 || method == 1);
        const cv::Point loc = use_min ? min_loc : max_loc;
        out->x = loc.x;
        out->y = loc.y;
        out->score = use_min ? min_val : max_val;
        return 0;
    } catch (const std::exception& e) {
        if (err && err_len) {
            std::strncpy(err, e.what(), err_len - 1);
            err[err_len - 1] = '\0';
        }
        return 1;
    } catch (...) {
        if (err && err_len) {
            std::strncpy(err, "unknown native error", err_len - 1);
            err[err_len - 1] = '\0';
        }
        return 1;
    }
}

}  // extern "C"