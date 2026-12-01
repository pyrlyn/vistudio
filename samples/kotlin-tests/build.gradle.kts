plugins { kotlin("jvm") version "2.4.21" }

repositories { mavenCentral() }

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_11) }
}
tasks.withType<JavaCompile>().configureEach {
    sourceCompatibility = "11"
    targetCompatibility = "11"
}

// One JUnit Platform run hosts all four frameworks: JUnit 5 (Jupiter), JUnit 4 (Vintage engine),
// kotlin.test (its JUnit 5 variant) and Kotest. The BOM aligns every JUnit artifact, including Kotest's.
dependencies {
    testImplementation(platform("org.junit:junit-bom:5.13.4"))
    testImplementation("org.junit.jupiter:junit-jupiter")
    testImplementation("junit:junit:4.13.2")
    testRuntimeOnly("org.junit.vintage:junit-vintage-engine")
    testImplementation(kotlin("test"))
    testImplementation("io.kotest:kotest-runner-junit5:6.2.7")
    testRuntimeOnly("org.junit.platform:junit-platform-launcher")
}

tasks.test { useJUnitPlatform() }