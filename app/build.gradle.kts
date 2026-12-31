import java.io.File
import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

val signingProps = Properties()
val localSigningPropsFile = rootProject.file("signing/keystore.properties")
if (localSigningPropsFile.exists()) {
    localSigningPropsFile.inputStream().use { signingProps.load(it) }
}

fun signingValue(propKey: String, envKey: String): String? =
    System.getenv(envKey)?.takeIf { it.isNotBlank() }
        ?: signingProps.getProperty(propKey)?.takeIf { it.isNotBlank() }

val releaseStoreFilePath = signingValue("storeFile", "SIGNING_KEYSTORE_PATH")?.let { raw ->
    val rawFile = File(raw)
    if (rawFile.isAbsolute) rawFile else rootProject.file("signing/$raw")
}
val hasReleaseSigning = releaseStoreFilePath != null &&
    releaseStoreFilePath.exists() &&
    !signingValue("storePassword", "SIGNING_KEYSTORE_PASSWORD").isNullOrBlank() &&
    !signingValue("keyAlias", "SIGNING_KEY_ALIAS").isNullOrBlank() &&
    !signingValue("keyPassword", "SIGNING_KEY_PASSWORD").isNullOrBlank()

android {
    namespace = "com.local.voicetranscription"
    compileSdk = 36
    ndkVersion = "27.1.12297006"

    defaultConfig {
        applicationId = "com.local.voicetranscription"
        minSdk = 29
        targetSdk = 36
        versionCode = 15
        versionName = "2.0.1"

        ndk {
            abiFilters += listOf("arm64-v8a")
        }

        externalNativeBuild {
            cmake {
                cFlags += listOf("-O3", "-march=armv8.2-a+dotprod", "-fvisibility=hidden")
                cppFlags += listOf("-std=c++17", "-O3", "-march=armv8.2-a+dotprod", "-fvisibility=hidden")
                arguments += listOf("-DANDROID_STL=c++_static")
            }
        }
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                storeFile = releaseStoreFilePath
                storePassword = signingValue("storePassword", "SIGNING_KEYSTORE_PASSWORD")
                keyAlias = signingValue("keyAlias", "SIGNING_KEY_ALIAS")
                keyPassword = signingValue("keyPassword", "SIGNING_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
            // Use persistent release keystore when configured (local signing/ or GitHub Actions secrets);
            // external source builders without the keystore automatically fall back to debug signing.
            signingConfig = if (hasReleaseSigning) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
            }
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

    externalNativeBuild {
        cmake {
            path = file("src/main/cpp/CMakeLists.txt")
            version = "3.22.1"
        }
    }

    androidResources {
        // Keep .gz model assets uncompressed inside the APK so extraction is instant and zero extra bloat
        noCompress += listOf("gz", "tzf", "onnx")
    }

    packaging {
        jniLibs {
            useLegacyPackaging = false
        }
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("androidx.constraintlayout:constraintlayout:2.2.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.9.0")
}
