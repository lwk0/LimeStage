from PIL import Image
import os

src = os.path.join(os.path.dirname(__file__), "AppIconSource.jpg")
img = Image.open(src).convert("RGBA")
assets = os.path.dirname(__file__)

# 应用磁贴/商店图标
targets = {
    "StoreLogo.png": 50,
    "Square150x150Logo.scale-200.png": 300,
    "Square44x44Logo.scale-200.png": 88,
    "Square44x44Logo.targetsize-24_altform-unplated.png": 24,
    "Square44x44Logo.targetsize-48_altform-lightunplated.png": 48,
    "LockScreenLogo.scale-200.png": 48,
    "SplashScreen.scale-200.png": 620,      # 正方形内容，居中放入 1240x600 画布
    "Wide310x150Logo.scale-200.png": 620,   # 正方形内容，居中放入 620x300 画布
}

for name, size in targets.items():
    resized = img.resize((size, size), Image.LANCZOS)
    if name == "SplashScreen.scale-200.png":
        canvas = Image.new("RGBA", (1240, 600), (7, 7, 7, 255))
        canvas.paste(resized, ((1240 - size) // 2, (600 - size) // 2), resized)
        canvas.save(os.path.join(assets, name))
    elif name == "Wide310x150Logo.scale-200.png":
        canvas = Image.new("RGBA", (620, 300), (7, 7, 7, 255))
        canvas.paste(resized, ((620 - size) // 2, (300 - size) // 2), resized)
        canvas.save(os.path.join(assets, name))
    else:
        resized.save(os.path.join(assets, name))
    print("saved", name)

# ICO：多尺寸（带透明）
ico_sizes = [(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)]
img.save(os.path.join(assets, "AppIcon.ico"), format="ICO", sizes=ico_sizes)
print("saved AppIcon.ico")
