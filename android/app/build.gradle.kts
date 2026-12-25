plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "com.echolink.app"
        compileSdk = 36
    ndkVersion = "28.2.13676358"

    defaultConfig {
        applicationId = "com.echolink.app"
        minSdk = 26
        targetSdk = 35
        versionCode = 42
        versionName = "0.9.0"

        // 四种 ABI 全打：
        // - arm64-v8a：主流手机（性能最好，Oboe 低延迟路径最完整）
        // - armeabi-v7a：老 32 位手机 / 廉价平板
        // - x86_64：模拟器与少数平板（也方便在没有真机时验证界面）
        // 原生代码是纯 C++17，没有架构相关分支；Oboe prefab 四种都提供。
        ndk {
            abiFilters += listOf("arm64-v8a", "armeabi-v7a", "x86_64")
        }

        externalNativeBuild {
            cmake {
                arguments += listOf("-DANDROID_STL=c++_shared")
                cppFlags += listOf("-std=c++17")
            }
        }
    }

    externalNativeBuild {
        cmake {
            path = file("src/main/cpp/CMakeLists.txt")
            version = "3.22.1"
        }
    }

    buildFeatures {
        compose = true
        prefab = true
        buildConfig = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

        buildTypes {
        debug {
            isMinifyEnabled = false
            // 调试包允许的额外日志，与 release 一致的低延迟参数。
        }
        release {
            isMinifyEnabled = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
    }

    packaging {
        jniLibs {
            useLegacyPackaging = false
        }
        }
    }

    kotlin {
        compilerOptions {
            jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17)
        }
    }

    dependencies {
        implementation("androidx.core:core-ktx:1.15.0")
        implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
        implementation("androidx.lifecycle:lifecycle-service:2.8.7")
        implementation("androidx.activity:activity-compose:1.10.1")

        implementation(platform("androidx.compose:compose-bom:2026.02.00"))
        implementation("androidx.compose.ui:ui")
        implementation("androidx.compose.ui:ui-graphics")
        implementation("androidx.compose.ui:ui-tooling-preview")
        // UI 全部使用 Mochi Compose（核心不依赖 Material3）
        implementation("io.github.feice11:mochi-compose:0.7.0")
        implementation("io.github.feice11:mochi-icons:0.7.0")

    // Oboe 通过 prefab 提供 CMake 里的 oboe::oboe 目标
    implementation("com.google.oboe:oboe:1.9.3")

    testImplementation("junit:junit:4.13.2")
    // Android SDK 里的 org.json 在单元测试中是桩实现（调用即抛 "Stub!"），
    // 想在 JVM 上真正验证 JSON 解析，必须引入官方实现。
    testImplementation("org.json:json:20240303")
    debugImplementation("androidx.compose.ui:ui-tooling")
}
