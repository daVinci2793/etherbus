package com.usbanywhere.ui

import androidx.compose.ui.input.key.Key
import androidx.compose.ui.test.ExperimentalTestApi
import androidx.compose.ui.test.assertIsFocused
import androidx.compose.ui.test.assertIsNotFocused
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.junit4.StateRestorationTester
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performKeyInput
import androidx.compose.ui.test.pressKey
import androidx.test.espresso.Espresso.pressBack
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.usbanywhere.theme.EtherBusTheme
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class AppNavigationTest {
    @get:Rule val compose = createComposeRule()

    @Test
    fun selectedTabSurvivesStateRestoration() {
        val restoration = StateRestorationTester(compose)
        restoration.setContent { EtherBusTheme { AppNavHost() } }
        compose.onNodeWithTag("tab-SETTINGS").performClick().assertIsSelected()
        restoration.emulateSavedInstanceStateRestore()
        compose.onNodeWithTag("tab-SETTINGS").assertIsSelected()
    }

    @Test
    @OptIn(ExperimentalTestApi::class)
    fun tvRailSupportsDpadBackAndStateRestoration() {
        InstrumentationRegistry.getInstrumentation().setInTouchMode(false)
        val restoration = StateRestorationTester(compose)
        restoration.setContent { EtherBusTheme { AppNavHost(isTvMode = true) } }
        compose.onNodeWithTag("tab-SERVER").assertIsFocused().performKeyInput {
            pressKey(Key.DirectionRight)
        }
        compose.onNodeWithTag("tab-SERVER").assertIsNotFocused()
        pressBack()
        compose.onNodeWithTag("tab-SERVER").assertIsFocused().performKeyInput {
            pressKey(Key.DirectionDown)
        }
        compose.onNodeWithTag("tab-GAMEPAD").assertIsFocused().performKeyInput {
            pressKey(Key.DirectionCenter)
        }
        compose.onNodeWithTag("tab-GAMEPAD").assertIsSelected()
        restoration.emulateSavedInstanceStateRestore()
        compose.onNodeWithTag("tab-GAMEPAD").assertIsSelected().assertIsFocused()
    }
}
