#import <UIKit/UIKit.h>
#import <QuartzCore/CADisplayLink.h>
// The Cyber-generated <Project>.hpp is injected by the Xcode build settings.
@interface CyberApplicationDelegate : UIResponder <UIApplicationDelegate>
@property(nonatomic, strong) UIWindow *window;
@property(nonatomic, strong) CADisplayLink *displayLink;
@property(nonatomic, strong) UIViewController *controller;
@property(nonatomic, assign) CFTimeInterval lastTime;
@end

@implementation CyberApplicationDelegate
- (BOOL)application:(UIApplication *)app didFinishLaunchingWithOptions:(NSDictionary *)options {
	(void)app;
	(void)options;
	self.window = [[UIWindow alloc] initWithFrame:[UIScreen mainScreen].bounds];
	self.controller = [[UIViewController alloc] init];
	self.controller.view.backgroundColor = [UIColor blackColor];
	self.window.rootViewController = self.controller;
	[self.window makeKeyAndVisible];
	OnStart();
	self.lastTime = CACurrentMediaTime();
	self.displayLink = [CADisplayLink displayLinkWithTarget:self selector:@selector(frame:)];
	[self.displayLink addToRunLoop:[NSRunLoop mainRunLoop] forMode:NSRunLoopCommonModes];
	return YES;
}
- (void)frame:(CADisplayLink *)link {
	CFTimeInterval now = link.timestamp;
	float dt = (float)(now - self.lastTime);
	self.lastTime = now;
	if (dt > 0.1f) dt = 0.1f;
	OnTick(dt);
}
- (void)applicationWillResignActive:(UIApplication *)application { (void)application; self.displayLink.paused = YES; }
- (void)applicationDidBecomeActive:(UIApplication *)application { (void)application; self.lastTime = CACurrentMediaTime(); self.displayLink.paused = NO; }
- (void)applicationWillTerminate:(UIApplication *)application {
	(void)application;
	[self.displayLink invalidate];
	OnStop();
}
@end

int main(int argc, char *argv[]) {
	@autoreleasepool { return UIApplicationMain(argc, argv, nil, NSStringFromClass([CyberApplicationDelegate class])); }
}
