// Android NativeActivity / EGL ES 2 bridge for Cyber mobile demo.
// Cyber owns all UI layout and interaction logic. This file owns only platform
// lifecycle, GLES2 primitives, font rasterization, touch transport and a tiny
// host-allocated state arena (native Cyber globals are not yet production-ready).
// The Cyber-generated <Project>.hpp is provided with compiler -include.
#include <android_native_app_glue.h>
#include <android/input.h>
#include <android/log.h>
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <time.h>
#include <stddef.h>
#include <cmath>
#include <cstdio>
#include <vector>
#include "demo_font.h"

namespace {
constexpr float kWidth = 360.0f;
constexpr float kPi2 = 6.28318530718f;
struct Vertex { GLfloat x, y, r, g, b, a; };
struct State {
	int32_t integers[8] {};
	float floats[8] {};
	std::vector<Vertex> vertices;
	EGLDisplay display = EGL_NO_DISPLAY;
	EGLSurface surface = EGL_NO_SURFACE;
	EGLContext context = EGL_NO_CONTEXT;
	GLuint program = 0;
	GLint locationSize = -1;
	GLint locationPosition = -1;
	GLint locationColor = -1;
	int pixelWidth = 0;
	int pixelHeight = 0;
	float logicalHeight = 720.0f;
	bool active = false;
} g;

void triangle(float ax, float ay, float bx, float by, float cx, float cy,
			  float r, float green, float b, float a) {
	g.vertices.push_back({ax,ay,r,green,b,a});
	g.vertices.push_back({bx,by,r,green,b,a});
	g.vertices.push_back({cx,cy,r,green,b,a});
}

void quad(float x, float y, float w, float h, float r, float green, float b, float a) {
	if (!(w > 0.0f) || !(h > 0.0f)) return;
	triangle(x,y,x+w,y,x,y+h,r,green,b,a);
	triangle(x+w,y,x+w,y+h,x,y+h,r,green,b,a);
}

const char* label(int id) {
	static const char* const labels[] = {
		"CYBER MOBILE", "NATIVE ANDROID  /  CYBER + GLES", "COUNT", "TOUCHES", "FPS",
		"TOUCH PLAYGROUND", "DRAG THE BLUE BALL", "ADD +1", "RESET",
		"PAUSE", "DARK", "LIGHT", "PAUSED", "RUNNING", "RESUME", "RESUMES"
	};
	return id >= 0 && id < static_cast<int>(sizeof(labels)/sizeof(labels[0])) ? labels[id] : "";
}

void rasterText(const char* text, float x, float y, float size, float r, float green, float b) {
	if (!text || size <= 0.0f) return;
	// Per-glyph geometry is batched with all the rectangles into ONE GLES draw.
	for (int k = 0; text[k] && k < 128; ++k) {
		const unsigned char c = static_cast<unsigned char>(text[k]);
		if (c < 32 || c > 126) continue;
		const uint8_t* glyph = kCyberGlyphs[c - 32];
		for (int row = 0; row < 12; ++row) {
			const uint8_t bits = glyph[row];
			for (int col = 0; col < 8; ++col)
				if ((bits & (1u << col)) != 0)
					quad(x + (k * 9 + col) * size, y + row * size, size, size, r, green, b, 1.0f);
		}
	}
}

GLuint shader(GLenum type, const char* source) {
	GLuint s = glCreateShader(type);
	glShaderSource(s, 1, &source, nullptr);
	glCompileShader(s);
	GLint ok = 0;
	glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
	if (ok == GL_FALSE) {
		char log[512] {};
		glGetShaderInfoLog(s, sizeof(log), nullptr, log);
		__android_log_print(ANDROID_LOG_ERROR, "Cyber", "GLES shader: %s", log);
		glDeleteShader(s);
		return 0;
	}
	return s;
}

bool createWindow(android_app* app) {
	if (!app->window) return false;
	const EGLint configAttributes[] = {
		EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
		EGL_SURFACE_TYPE, EGL_WINDOW_BIT,
		EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8,
		EGL_ALPHA_SIZE, 8, EGL_NONE
	};
	g.display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
	if (g.display == EGL_NO_DISPLAY || eglInitialize(g.display, nullptr, nullptr) != EGL_TRUE) return false;
	EGLConfig config {};
	EGLint configs = 0;
	if (eglChooseConfig(g.display, configAttributes, &config, 1, &configs) != EGL_TRUE || configs < 1) return false;
	EGLint visualId = 0;
	eglGetConfigAttrib(g.display, config, EGL_NATIVE_VISUAL_ID, &visualId);
	ANativeWindow_setBuffersGeometry(app->window, 0, 0, visualId);
	g.surface = eglCreateWindowSurface(g.display, config, app->window, nullptr);
	const EGLint contextAttributes[] = {EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE};
	g.context = eglCreateContext(g.display, config, EGL_NO_CONTEXT, contextAttributes);
	if (g.surface == EGL_NO_SURFACE || g.context == EGL_NO_CONTEXT
		|| eglMakeCurrent(g.display, g.surface, g.surface, g.context) != EGL_TRUE) return false;
	static const char* vertex =
		"attribute vec2 aPosition; attribute vec4 aColor; uniform vec2 uCanvas; "
		"varying vec4 vColor; void main() { "
		"gl_Position = vec4(aPosition.x * 2.0/uCanvas.x - 1.0, "
		"1.0 - aPosition.y * 2.0/uCanvas.y, 0.0, 1.0); vColor = aColor; }";
	static const char* fragment =
		"precision mediump float; varying vec4 vColor; "
		"void main() { gl_FragColor = vColor; }";
	GLuint vs = shader(GL_VERTEX_SHADER, vertex);
	GLuint fs = shader(GL_FRAGMENT_SHADER, fragment);
	if (vs == 0 || fs == 0) {
		glDeleteShader(vs);
		glDeleteShader(fs);
		return false;
	}
	g.program = glCreateProgram();
	glAttachShader(g.program, vs);
	glAttachShader(g.program, fs);
	glBindAttribLocation(g.program, 0, "aPosition");
	glBindAttribLocation(g.program, 1, "aColor");
	glLinkProgram(g.program);
	glDeleteShader(vs);
	glDeleteShader(fs);
	GLint ok = 0;
	glGetProgramiv(g.program, GL_LINK_STATUS, &ok);
	if (!ok) {
		__android_log_print(ANDROID_LOG_ERROR, "Cyber", "GLES program link failed");
		return false;
	}
	g.locationPosition = 0;
	g.locationColor = 1;
	g.locationSize = glGetUniformLocation(g.program, "uCanvas");
	glDisable(GL_DEPTH_TEST);
	glEnable(GL_BLEND);
	glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
	g.active = true;
	return true;
}

void destroyWindow() {
	g.active = false;
	g.vertices.clear();
	if (g.display == EGL_NO_DISPLAY) return;
	if (g.program != 0) {
		glDeleteProgram(g.program);
		g.program = 0;
	}
	eglMakeCurrent(g.display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
	if (g.context != EGL_NO_CONTEXT) eglDestroyContext(g.display, g.context);
	if (g.surface != EGL_NO_SURFACE) eglDestroySurface(g.display, g.surface);
	eglTerminate(g.display);
	g.display = EGL_NO_DISPLAY;
	g.context = EGL_NO_CONTEXT;
	g.surface = EGL_NO_SURFACE;
}

void render() {
	if (!g.active) return;
	EGLint width = 0, height = 0;
	if (!eglQuerySurface(g.display, g.surface, EGL_WIDTH, &width) ||
		!eglQuerySurface(g.display, g.surface, EGL_HEIGHT, &height) || width <= 0 || height <= 0) return;
	g.pixelWidth = width;
	g.pixelHeight = height;
	g.logicalHeight = kWidth * static_cast<float>(height) / static_cast<float>(width);
	glViewport(0, 0, width, height);
	glClearColor(0.035f, 0.045f, 0.075f, 1.0f);
	glClear(GL_COLOR_BUFFER_BIT);
	g.vertices.clear();
	OnRender(kWidth, g.logicalHeight);
	if (!g.vertices.empty()) {
		glUseProgram(g.program);
		glUniform2f(g.locationSize, kWidth, g.logicalHeight);
		glEnableVertexAttribArray(g.locationPosition);
		glEnableVertexAttribArray(g.locationColor);
		glBindBuffer(GL_ARRAY_BUFFER, 0);
		const unsigned char* data = reinterpret_cast<const unsigned char*>(g.vertices.data());
		glVertexAttribPointer(g.locationPosition, 2, GL_FLOAT, GL_FALSE, sizeof(Vertex), data);
		glVertexAttribPointer(g.locationColor, 4, GL_FLOAT, GL_FALSE, sizeof(Vertex), data + offsetof(Vertex,r));
		glDrawArrays(GL_TRIANGLES, 0, static_cast<GLsizei>(g.vertices.size()));
		glDisableVertexAttribArray(g.locationPosition);
		glDisableVertexAttribArray(g.locationColor);
	}
	if (eglSwapBuffers(g.display, g.surface) != EGL_TRUE) {
		__android_log_print(ANDROID_LOG_WARN, "Cyber", "EGL swap failed; waiting for surface recreation");
		destroyWindow();
	}
}

int32_t onInput(android_app*, AInputEvent* event) {
	if (AInputEvent_getType(event) != AINPUT_EVENT_TYPE_MOTION) return 0;
	if (AMotionEvent_getPointerCount(event) < 1) return 0;
	const int raw = AMotionEvent_getAction(event);
	const int masked = raw & AMOTION_EVENT_ACTION_MASK;
	int action = -1;
	if (masked == AMOTION_EVENT_ACTION_DOWN) action = 0;
	else if (masked == AMOTION_EVENT_ACTION_UP) action = 1;
	else if (masked == AMOTION_EVENT_ACTION_MOVE) action = 2;
	else if (masked == AMOTION_EVENT_ACTION_CANCEL) action = 3;
	// Demo intentionally tracks one pointer only; ignore secondary pointer events.
	if (action < 0 || g.pixelWidth <= 0) return 0;
	const float x = AMotionEvent_getX(event, 0) * kWidth / g.pixelWidth;
	const float y = AMotionEvent_getY(event, 0) * kWidth / g.pixelWidth;
	OnTouch(action, x, y);
	return 1;
}

void onCommand(android_app* app, int32_t command) {
	switch (command) {
		case APP_CMD_INIT_WINDOW:
			if (g.display != EGL_NO_DISPLAY) destroyWindow();
			if (!createWindow(app)) {
				__android_log_print(ANDROID_LOG_ERROR, "Cyber", "Unable to initialize EGL/GLES2");
				destroyWindow();
			}
			break;
		case APP_CMD_TERM_WINDOW:
			destroyWindow();
			break;
		case APP_CMD_GAINED_FOCUS:
			g.active = g.display != EGL_NO_DISPLAY;
			OnResume();
			break;
		case APP_CMD_LOST_FOCUS:
			OnPause();
			g.active = false;
			break;
		default: break;
	}
}
} // namespace

// App-specific native host bindings for Cyber. Exports are plain C ABI; no JNI
// for game state or UI layout. Bounds-check indices to avoid invalid memory.
extern "C" int32_t CyberDemoGetI32(int32_t key) {
	return key >= 0 && key < 8 ? g.integers[key] : 0;
}
extern "C" void CyberDemoSetI32(int32_t key, int32_t value) {
	if (key >= 0 && key < 8) g.integers[key] = value;
}
extern "C" float CyberDemoGetF32(int32_t key) {
	return key >= 0 && key < 8 ? g.floats[key] : 0.0f;
}
extern "C" void CyberDemoSetF32(int32_t key, float value) {
	if (key >= 0 && key < 8 && std::isfinite(value)) g.floats[key] = value;
}
extern "C" void CyberDemoRect(float x, float y, float w, float h,
							   float r, float green, float b, float a) {
	quad(x, y, w, h, r, green, b, a);
}
extern "C" void CyberDemoCircle(float x, float y, float radius,
								 float r, float green, float b, float a) {
	if (radius <= 0.0f) return;
	const int segments = 32;
	for (int i = 0; i < segments; ++i) {
		const float u = kPi2 * static_cast<float>(i) / segments;
		const float v = kPi2 * static_cast<float>(i + 1) / segments;
		triangle(x,y, x+radius*std::cos(u),y+radius*std::sin(u),
			x+radius*std::cos(v),y+radius*std::sin(v), r,green,b,a);
	}
}
extern "C" void CyberDemoText(int32_t id, float x, float y, float size,
							   float r, float green, float b) {
	rasterText(label(id),x,y,size,r,green,b);
}
extern "C" void CyberDemoNumber(int32_t value, float x, float y, float size,
								 float r, float green, float b) {
	char buffer[20] {};
	std::snprintf(buffer, sizeof(buffer), "%d", value);
	rasterText(buffer,x,y,size,r,green,b);
}

extern "C" void android_main(android_app* app) {
	app->onAppCmd = onCommand;
	app->onInputEvent = onInput;
	OnStart();
	timespec last {};
	clock_gettime(CLOCK_MONOTONIC, &last);
	float elapsed = 0.0f;
	int frames = 0;
	while (!app->destroyRequested) {
		int events = 0;
		android_poll_source* source = nullptr;
		int result;
		while ((result = ALooper_pollOnce(g.active ? 0 : -1, nullptr, &events,
					reinterpret_cast<void**>(&source))) >= 0) {
			if (source) source->process(app, source);
			if (app->destroyRequested) break;
		}
		if (app->destroyRequested) break;
		timespec now {};
		clock_gettime(CLOCK_MONOTONIC, &now);
		float dt = static_cast<float>(now.tv_sec-last.tv_sec)
				+ static_cast<float>(now.tv_nsec-last.tv_nsec)/1000000000.0f;
		last = now;
		if (!g.active) {
			elapsed = 0.0f;
			frames = 0;
			continue;
		}
		if (dt < 0.0f) dt = 0.0f;
		if (dt > 0.1f) dt = 0.1f;
		OnTick(dt);
		render();
		elapsed += dt;
		++frames;
		if (elapsed >= 1.0f) {
			CyberDemoSetI32(5, static_cast<int32_t>(static_cast<float>(frames)/elapsed+0.5f));
			elapsed = 0.0f;
			frames = 0;
		}
		timespec interval {0, 16000000};
		nanosleep(&interval, nullptr);
	}
	destroyWindow();
	OnStop();
}
