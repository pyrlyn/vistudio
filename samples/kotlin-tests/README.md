# Kotlin tests sample

A Kotlin/JVM Gradle project whose tests use JUnit 5, JUnit 4, kotlin.test and Kotest on one JUnit Platform run, plus a JUnit 5 test written in Java. It exercises Vistudio's Test Explorer integration and the editor's **Run test | Debug test** lenses (T34).

| File | Framework | What it shows |
| --- | --- | --- |
| `src/test/kotlin/calc/JUnit5CalculatorTest.kt` | JUnit 5 | passing test with output, `@DisplayName`, a test that **fails on purpose**, `@Disabled`, `@ParameterizedTest` (three invocations), `@Nested` class |
| `src/test/kotlin/calc/JUnit4CalculatorTest.kt` | JUnit 4 (Vintage engine) | passing test, `@Ignore` |
| `src/test/kotlin/calc/KotlinTestCalculatorTest.kt` | kotlin.test | test name with spaces (backticks) |
| `src/test/kotlin/calc/CalculatorSpec.kt` | Kotest `FunSpec` | two tests in a spec |
| `src/test/java/calc/JavaCalculatorTest.java` | JUnit 5 | Java test next to Kotlin tests |

`failsOnPurpose` fails by design, so `gradlew test` reports one failure. Vistudio's own test runs set `ignoreFailures` and report the failure in Test Explorer instead.

Build and test outside Visual Studio (Gradle 8.14.7 wrapper, JDK 11 or newer):

```bat
gradlew.bat test
```

Versions: Kotlin 2.4.21, JUnit BOM 5.13.4 (JUnit 6 needs Java 17), JUnit 4.13.2, Kotest 6.2.7 (built on JUnit Platform 1.13.4, aligned by the BOM).