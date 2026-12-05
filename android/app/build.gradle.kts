import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import java.net.URI
import java.security.MessageDigest

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// scrcpy-server bundled for screen sharing (PROTOCOL §5). Pinned version + official SHA-256
// (from Genymobile/scrcpy doc/build.md and install_release.sh for v3.3.4).
val scrcpyVersion = "3.3.4"
val scrcpySha256 = "8588238c9a5a00aa542906b6ec7e6d5541d9ffb9b5d0f6e1bc0e365e2303079e"

/**
 * Generates the app's extra assets:
 *  - ui/                : copy of the shared web UI from ../../ui (repo root /ui)
 *  - scrcpy-server.jar  : downloaded once from the official GitHub release, SHA-256 verified
 *  - scrcpy-version.txt : the version string the server must be started with
 */
abstract class DevconAssetsTask : DefaultTask() {
    @get:Internal abstract val uiDir: DirectoryProperty
    @get:Internal abstract val cacheDir: DirectoryProperty
    @get:Input abstract val version: Property<String>
    @get:Input abstract val sha256: Property<String>
    @get:OutputDirectory abstract val outputDir: DirectoryProperty

    @TaskAction
    fun run() {
        val out = outputDir.get().asFile
        out.deleteRecursively()
        out.mkdirs()

        val ui = uiDir.get().asFile
        val uiOut = File(out, "ui")
        if (ui.isDirectory && File(ui, "index.html").exists()) {
            ui.copyRecursively(uiOut, overwrite = true)
        } else {
            logger.warn("DevCon: ../ui/index.html not found - bundling a placeholder page")
            uiOut.mkdirs()
            File(uiOut, "index.html").writeText(
                "<!doctype html><meta charset=utf-8><meta name=viewport content='width=device-width'>" +
                    "<title>DevCon</title><body style='font-family:sans-serif;padding:24px'>" +
                    "<h2>DevCon</h2><p>The shared UI was not bundled in this build.</p></body>"
            )
        }

        val cache = cacheDir.get().asFile.apply { mkdirs() }
        val jar = File(cache, "scrcpy-server-v${version.get()}")
        fun sha(f: File): String = MessageDigest.getInstance("SHA-256").digest(f.readBytes())
            .joinToString("") { "%02x".format(it) }
        if (!jar.exists() || sha(jar) != sha256.get()) {
            val url = "https://github.com/Genymobile/scrcpy/releases/download/v${version.get()}/scrcpy-server-v${version.get()}"
            logger.lifecycle("DevCon: downloading $url")
            URI(url).toURL().openStream().use { input -> jar.outputStream().use { input.copyTo(it) } }
        }
        val actual = sha(jar)
        if (actual != sha256.get()) {
            jar.delete()
            throw GradleException("scrcpy-server SHA-256 mismatch: expected ${sha256.get()}, got $actual")
        }
        jar.copyTo(File(out, "scrcpy-server.jar"), overwrite = true)
        File(out, "scrcpy-version.txt").writeText(version.get())
    }
}

android {
    namespace = "org.selfhosted.devcon"
    compileSdk = 36

    defaultConfig {
        applicationId = "org.selfhosted.devcon"
        minSdk = 30
        targetSdk = 36
        versionCode = (System.getenv("VERSION_CODE") ?: "1").toInt()
        versionName = System.getenv("VERSION_NAME") ?: "1.0-dev"
    }

    signingConfigs {
        create("release") {
            val ks = System.getenv("KEYSTORE_FILE")
            if (!ks.isNullOrBlank() && file(ks).exists()) {
                storeFile = file(ks)
                storePassword = System.getenv("KEYSTORE_PASSWORD")
                keyAlias = System.getenv("KEY_ALIAS")
                keyPassword = System.getenv("KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            val ks = System.getenv("KEYSTORE_FILE")
            signingConfig = if (!ks.isNullOrBlank() && file(ks).exists())
                signingConfigs.getByName("release") else signingConfigs.getByName("debug")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures { buildConfig = true }

    lint {
        // Sideloaded owner-only app: don't let lint-vital block the CI release build.
        checkReleaseBuilds = false
        abortOnError = false
    }

    packaging {
        resources { excludes += setOf("META-INF/*.version", "META-INF/LICENSE*", "META-INF/NOTICE*", "META-INF/versions/9/OSGI-INF/MANIFEST.MF") }
    }
}

androidComponents {
    onVariants { variant ->
        val name = "devconAssets" + variant.name.replaceFirstChar { it.uppercase() }
        val task = tasks.register<DevconAssetsTask>(name) {
            uiDir.set(rootProject.layout.projectDirectory.dir("../ui"))
            cacheDir.set(rootProject.layout.projectDirectory.dir(".gradle/scrcpy-cache"))
            version.set(scrcpyVersion)
            sha256.set(scrcpySha256)
            outputs.upToDateWhen { false } // ui/ changes often; copying is cheap
        }
        variant.sources.assets?.addGeneratedSourceDirectory(task, DevconAssetsTask::outputDir)
    }
}

kotlin {
    compilerOptions { jvmTarget.set(JvmTarget.JVM_17) }
}

dependencies {
    implementation("androidx.core:core-ktx:1.18.0")
    implementation("androidx.appcompat:appcompat:1.8.0")
    implementation("androidx.webkit:webkit:1.18.0")
    implementation("androidx.biometric:biometric:1.1.0")
    // adb self-pairing / connection to the phone's own adbd (Wireless debugging), PROTOCOL §5
    implementation("com.github.MuntashirAkon:libadb-android:3.1.1") // JitPack
    implementation("org.conscrypt:conscrypt-android:2.9.0")
}
