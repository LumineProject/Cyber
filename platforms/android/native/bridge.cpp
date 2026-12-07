// Compiled using Android NDK. The Cyber-generated <Project>.hpp is injected
// by the builder (-include), keeping ABI names owned by cyberc.
#include <android_native_app_glue.h>
#include <android/log.h>
#include <time.h>

static void on_command(android_app* app, int32_t command) {
	(void)app;
	if (command == APP_CMD_INIT_WINDOW) __android_log_print(ANDROID_LOG_INFO, "Cyber", "Window ready");
}

extern "C" void android_main(android_app* app) {
	app->onAppCmd = on_command;
	OnStart();
	struct timespec last {};
	clock_gettime(CLOCK_MONOTONIC, &last);
	while (!app->destroyRequested) {
		int events = 0;
		android_poll_source* source = nullptr;
		int result;
		while ((result = ALooper_pollOnce(app->window != nullptr ? 0 : -1, nullptr, &events,
					reinterpret_cast<void**>(&source))) >= 0) {
			if (source) source->process(app, source);
			if (app->destroyRequested) break;
		}
		if (app->destroyRequested) break;
		if (!app->window) continue;
		timespec now {};
		clock_gettime(CLOCK_MONOTONIC, &now);
		float dt = static_cast<float>(now.tv_sec - last.tv_sec)
			+ static_cast<float>(now.tv_nsec - last.tv_nsec) / 1000000000.0f;
		last = now;
		if (dt > 0.1f) dt = 0.1f;
		OnTick(dt);
		timespec interval {0, 16000000};
		nanosleep(&interval, nullptr);
	}
	OnStop();
}
