package calc;

import static org.junit.jupiter.api.Assertions.assertEquals;

import org.junit.jupiter.api.Test;

class JavaCalculatorTest {
    @Test
    void addsFromJava() {
        assertEquals(9, new Calculator().add(4, 5));
    }
}