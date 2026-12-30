import com.android.zipflinger.ZipArchive
import com.android.zipflinger.ZipMap
import com.android.zipflinger.ZipSource
import java.nio.file.Files
import java.nio.file.StandardCopyOption

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.serialization")
}

android {
    namespace = "com.omni.downloader"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.omni.downloader"
        minSdk = 26
        targetSdk = 34
        versionCode = 2
        versionName = "1.0.1"

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        vectorDrawables {
            useSupportLibrary = true
        }

        ndk {
            // The shipped package stays arm64; x86_64 is only for emulator native-code QA.
            val testAbi = providers.gradleProperty("omniTestAbi").orElse("arm64-v8a").get()
            require(testAbi in setOf("arm64-v8a", "x86_64"))
            abiFilters.add(testAbi)
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            signingConfig = signingConfigs.getByName("debug")
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
        debug {
            isMinifyEnabled = false
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        compose = true
    }

    composeOptions {
        kotlinCompilerExtensionVersion = "1.5.11"
    }

    packaging {
        jniLibs {
            useLegacyPackaging = true
        }
        resources {
            excludes += "/META-INF/{AL2.0,LGPL2.1}"
            excludes += "META-INF/INDEX.LIST"
            excludes += "META-INF/*.version"
            excludes += "DebugProbesKt.bin"
        }
    }
}

// The runtime packs contain two link-time archives. Copy compressed entries directly
// so Unix symlinks and executable modes survive, and never edit the cached AAR.
tasks.matching { it.name.startsWith("merge") && it.name.endsWith("NativeLibs") }.configureEach {
    doLast {
        val staticLibraries = mapOf(
            "libpython.zip.so" to "usr/lib/quickjs/libquickjs.a",
            "libffmpeg.zip.so" to "usr/lib/libOpenCL.a"
        )
        outputs.files.asFileTree.matching {
            include("**/libpython.zip.so", "**/libffmpeg.zip.so")
        }.forEach { archive ->
            val excluded = staticLibraries.getValue(archive.name)
            val index = ZipMap.from(archive.toPath())
            if (excluded in index.entries) {
                val source = ZipSource(index)
                index.entries.keys.filterNot { it == excluded }.forEach { source.select(it, it) }
                val target = temporaryDir.resolve("${archive.parentFile.name}-${archive.name}")
                Files.deleteIfExists(target.toPath())
                ZipArchive(target.toPath()).use { it.add(source) }
                Files.move(target.toPath(), archive.toPath(), StandardCopyOption.REPLACE_EXISTING)
            }
        }
    }
}

dependencies {
    // AndroidX & Lifecycle
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.core:core-splashscreen:1.0.1")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.7.0")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.7.0")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.7.0")
    implementation("androidx.activity:activity-compose:1.9.0")
    implementation("androidx.webkit:webkit:1.11.0")
    implementation("androidx.browser:browser:1.8.0")

    // Jetpack Compose
    val composeBom = platform("androidx.compose:compose-bom:2024.04.01")
    implementation(composeBom)
    androidTestImplementation(composeBom)
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")

    // Image Loading (Coil with Animated GIF & Video Frame Decoder support)
    implementation("io.coil-kt:coil-compose:2.6.0")
    implementation("io.coil-kt:coil-gif:2.6.0")
    implementation("io.coil-kt:coil-video:2.6.0")

    // Coroutines & Serialization
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.0")
    implementation("org.jetbrains.kotlinx:kotlinx-serialization-json:1.6.3")

    // Network (OkHttp for link redirection and sniffing)
    implementation("com.squareup.okhttp3:okhttp:4.12.0")

    // Native yt-dlp downloader plus FFmpeg. Aria2c is not selected by any request.
    implementation("io.github.junkfood02.youtubedl-android:library:0.18.1")
    implementation("io.github.junkfood02.youtubedl-android:ffmpeg:0.18.1")

    // Debug tooling
    debugImplementation("androidx.compose.ui:ui-tooling")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.8.0")
    androidTestImplementation("androidx.test.ext:junit:1.1.5")
    androidTestImplementation("androidx.test:runner:1.5.2")
    androidTestImplementation("androidx.compose.ui:ui-test-junit4")
}
